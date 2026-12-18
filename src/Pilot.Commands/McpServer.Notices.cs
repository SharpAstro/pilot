using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// Change notices for the design resources (PIL1187). The node has no design event and the designer writes draft files directly, so the server
/// itself watches: while a client has subscribed to a design's resource, one loop reads each subscribed design's record and chat every
/// <c>Poll</c> and compares with what it saw last (the version count, a hash of the draft's DESIGN.md and prototype.json, the chat's last entry),
/// and sends <c>notifications/resources/updated</c> for the URI subscribed to; a design added or removed is <c>notifications/resources/list_changed</c>.
/// </summary>
internal sealed partial class McpServer
{
    private static readonly TimeSpan DefaultPoll = TimeSpan.FromSeconds(15);

    /// <summary>What was seen of a design: its version count, its draft's content hash and its chat's last entry.</summary>
    private sealed record Seen(int Versions, string Draft, string Chat);

    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly object _noticeLock = new();
    private readonly Dictionary<string, HashSet<string>> _subscribed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Seen> _seen = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _listed;
    private TextWriter? _output;
    private CancellationTokenSource? _run;
    private Task? _notices;

    /// <summary>How long the notice loop waits between reads; tests pass milliseconds.</summary>
    internal TimeSpan Poll { get; init; } = DefaultPoll;

    /// <summary>Tests only: replaces the wait between reads, so a test lets one read run at a time instead of waiting on the clock.</summary>
    internal Func<CancellationToken, Task>? Pause { get; init; }

    /// <summary>Tests only: called after each round of reads (and its notices) has finished.</summary>
    internal Action? Ticked { get; init; }

    /// <summary>Writes a line to the client: replies and notices share the lock, so a notice never lands inside a reply.</summary>
    private async Task WriteAsync(TextWriter output, string line, CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken);
        try
        {
            await output.WriteLineAsync(line);
            await output.FlushAsync(cancellationToken);
        }
        finally
        {
            _writing.Release();
        }
    }

    private async Task<string> SubscribeAsync(JsonElement id, ResourceReadParams given, CancellationToken cancellationToken)
    {
        var uri = given.Uri;
        if (uri is null || !McpDesigns.Is(uri))
        {
            throw new McpException(ResourceNotFound, $"there is no subscribable resource {uri}; the design resources are (pilot://designs and below)");
        }
        var key = McpDesigns.DesignOf(uri);
        Seen? seen = null;
        HashSet<string>? list;
        try
        {
            var (target, here, unknown) = await ResolvedAsync(cancellationToken);
            if (unknown is not null)
            {
                throw new McpException(InternalError, unknown);
            }
            using var client = await NodeTargets.ConnectAsync(target, socket, cancellationToken, here: here);
            if (key is not null)
            {
                seen = await ObserveAsync(client, key, cancellationToken);
            }
            list = await ListIdsAsync(client, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException or WebSocketException or ObjectDisposedException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new McpException(InternalError, $"{Restarting} ({ex.Message})");
        }
        lock (_noticeLock)
        {
            var bucket = key ?? "";
            if (!_subscribed.TryGetValue(bucket, out var uris))
            {
                _subscribed[bucket] = uris = new HashSet<string>(StringComparer.Ordinal);
            }
            uris.Add(uri);
            if (seen is not null)
            {
                // A design already watched keeps what was seen first, so a change since the last poll is still told; a second subscribe must not absorb it.
                _seen.TryAdd(bucket, seen);
            }
            _listed ??= list;
        }
        StartNotices();
        Kept();
        return Reply(id, new EmptyResult(), McpJsonContext.Default.EmptyResult);
    }

    /// <summary>The HTTP endpoint's: called with every subscribed URI after a subscribe or unsubscribe, so the node keeps them across a restart.</summary>
    internal Action<string[]>? Keep { get; set; }

    private void Kept()
    {
        if (Keep is not { } keep)
        {
            return;
        }
        string[] uris;
        lock (_noticeLock)
        {
            uris = [.. _subscribed.Values.SelectMany(u => u).Order(StringComparer.Ordinal)];
        }
        keep(uris);
    }

    /// <summary>Subscribes to URIs kept from before a node restart. Nothing is read here: the node may not be up yet, and the first poll after a stream opens is what a later change is compared with.</summary>
    internal void Restore(IEnumerable<string> uris)
    {
        lock (_noticeLock)
        {
            foreach (var uri in uris.Where(McpDesigns.Is))
            {
                var key = McpDesigns.DesignOf(uri) ?? "";
                if (!_subscribed.TryGetValue(key, out var set))
                {
                    _subscribed[key] = set = new HashSet<string>(StringComparer.Ordinal);
                }
                set.Add(uri);
            }
        }
    }

    /// <summary>
    /// The HTTP endpoint's stream opened: notices go out on <paramref name="output"/> until <paramref name="cancellationToken"/> ends or
    /// <see cref="DetachStreamAsync"/> is called. While no stream is open nothing is sent (the loop does not run), so a notice then is dropped.
    /// </summary>
    internal async Task AttachStreamAsync(TextWriter output, CancellationToken cancellationToken)
    {
        // A stream this one replaces may still have its loop running: it ends first, or StartNotices would find it running and start none.
        await StopNoticesAsync();
        lock (_noticeLock)
        {
            _output = output;
            _run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }
        StartNotices();
    }

    /// <summary>
    /// The stream writing to <paramref name="output"/> closed: ends its notice loop and forgets it; the subscriptions stay for the next stream.
    /// Does nothing when another stream is attached by now (R1.6): a stream that ends after a reconnect already attached the next one must not
    /// stop that one's loop or clear its output. Only the run and loop seen attached with <paramref name="output"/> are stopped, and the fields
    /// are cleared only if they still hold it, since a new stream may attach while the stop is awaited.
    /// </summary>
    internal async Task DetachStreamAsync(TextWriter output)
    {
        CancellationTokenSource? run;
        Task? running;
        lock (_noticeLock)
        {
            if (!ReferenceEquals(_output, output))
            {
                return;
            }
            run = _run;
            running = _notices;
        }
        await StopAsync(run, running);
        lock (_noticeLock)
        {
            if (ReferenceEquals(_output, output))
            {
                _output = null;
                _run = null;
            }
        }
    }

    /// <summary>Whether a stream is attached now.</summary>
    internal bool StreamOpen => _output is not null;

    /// <summary>Tells the client its tool list is another node's now.</summary>
    internal static string ToolsListChanged => ToolsChanged;

    private string Unsubscribe(JsonElement id, ResourceReadParams given)
    {
        if (given.Uri is { } uri && McpDesigns.Is(uri))
        {
            lock (_noticeLock)
            {
                var key = McpDesigns.DesignOf(uri) ?? "";
                if (_subscribed.TryGetValue(key, out var uris) && uris.Remove(uri) && uris.Count == 0)
                {
                    _subscribed.Remove(key);
                    _seen.Remove(key);
                }
            }
            Kept();
        }
        return Reply(id, new EmptyResult(), McpJsonContext.Default.EmptyResult);
    }

    private void StartNotices()
    {
        if (_output is not { } output || _run is not { } run)
        {
            return;
        }
        lock (_noticeLock)
        {
            if (_notices is { IsCompleted: false })
            {
                return;
            }
            if (_subscribed.Count == 0)
            {
                // A stream opened by a session that subscribed to nothing has nothing to poll: no loop, until a subscribe starts one.
                return;
            }
            _notices = Task.Run(() => NoticesAsync(output, run.Token), run.Token);
        }
    }

    /// <summary>Ends the notice loop with the server.</summary>
    private async Task StopNoticesAsync()
    {
        Task? running;
        CancellationTokenSource? run;
        lock (_noticeLock)
        {
            running = _notices;
            run = _run;
        }
        await StopAsync(run, running);
    }

    /// <summary>Cancels <paramref name="run"/> and waits for <paramref name="running"/>, the loop it drove, to end.</summary>
    private static async Task StopAsync(CancellationTokenSource? run, Task? running)
    {
        if (run is not null)
        {
            await run.CancelAsync();
        }
        if (running is not null)
        {
            try
            {
                await running;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>One loop while anything is subscribed: wait, read, compare, tell. A read that fails waits for the next tick.</summary>
    private async Task NoticesAsync(TextWriter output, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await (Pause?.Invoke(cancellationToken) ?? Task.Delay(Poll, cancellationToken));
            bool more;
            try
            {
                more = await PollOnceAsync(output, cancellationToken);
            }
            finally
            {
                Ticked?.Invoke();
            }
            if (!more)
            {
                return;
            }
        }
    }

    /// <summary>One round of reads and notices; false when nothing is subscribed any more, which ends the loop.</summary>
    private async Task<bool> PollOnceAsync(TextWriter output, CancellationToken cancellationToken)
    {
        string[] keys;
        lock (_noticeLock)
        {
            if (_subscribed.Count == 0)
            {
                // The loop ends here, so it lets go of its slot under the same lock: a subscribe that lands before this task completes
                // then starts a fresh loop instead of finding this one still running and starting nothing (the review of #1203).
                _notices = null;
                return false;
            }
            keys = [.. _subscribed.Keys.Where(k => k.Length > 0)];
        }
        try
        {
            var (target, here, unknown) = await ResolvedAsync(cancellationToken);
            if (unknown is not null)
            {
                return true;
            }
            using var client = await NodeTargets.ConnectAsync(target, socket, cancellationToken, here: here);
            var changed = new List<string>();
            foreach (var key in keys)
            {
                Seen now;
                try
                {
                    now = await ObserveAsync(client, key, cancellationToken);
                }
                catch (McpException)
                {
                    continue;
                }
                lock (_noticeLock)
                {
                    if (_subscribed.TryGetValue(key, out var uris))
                    {
                        if (!_seen.TryGetValue(key, out var before))
                        {
                            // A subscription kept across a node restart (Restore) has seen nothing yet: this first read is what it is compared with.
                            _seen[key] = now;
                        }
                        else if (before != now)
                        {
                            _seen[key] = now;
                            changed.AddRange(uris);
                        }
                    }
                }
            }
            var ids = await ListIdsAsync(client, cancellationToken);
            var listChanged = false;
            lock (_noticeLock)
            {
                if (ids is not null)
                {
                    listChanged = _listed is not null && !_listed.SetEquals(ids);
                    _listed = ids;
                }
            }
            foreach (var uri in changed)
            {
                await WriteAsync(output, $$$"""{"jsonrpc":"2.0","method":"notifications/resources/updated","params":{"uri":"{{{JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(uri)}}}"}}""", cancellationToken);
            }
            if (listChanged)
            {
                await WriteAsync(output, """{"jsonrpc":"2.0","method":"notifications/resources/list_changed"}""", cancellationToken);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException or WebSocketException or ObjectDisposedException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // The node is away or answered oddly: try again at the next tick.
        }
        return true;
    }

    private async Task<HashSet<string>?> ListIdsAsync(NodeClient client, CancellationToken cancellationToken) =>
        await McpDesigns.ListAsync(client, Who, cancellationToken) is { } rows ? [.. rows.Select(r => r.ShownId)] : null;

    /// <summary>What a design is at now; refuses (as a read does) a design the node does not have.</summary>
    private async Task<Seen> ObserveAsync(NodeClient client, string id, CancellationToken cancellationToken)
    {
        var detail = await McpDesigns.ShowAsync(client, Who, id, cancellationToken);
        var answer = await client.SendAsync(new CommandRequest { Verb = Verbs.DesignChat, Target = Verbs.DesignTarget(detail.Row.Id), Who = Who }, cancellationToken);
        var chat = answer is { Success: true, Response: { Ok: true, DesignChat: { } page } }
            ? $"{page.Total}:{page.Entries.LastOrDefault()?.Index}"
            : "";
        return new Seen(detail.Versions.Length, await DraftHashAsync(DesignPaths.DraftFolder(detail), cancellationToken), chat);
    }

    private static async Task<string> DraftHashAsync(string? folder, CancellationToken cancellationToken)
    {
        if (folder is null || !Directory.Exists(folder))
        {
            return "";
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in new[] { DesignPaths.DocumentFile(folder), DesignPaths.PrototypeFile(folder) })
        {
            try
            {
                // Shared with a writer (and a rename or delete under it), so the read neither blocks the designer nor fails it.
                await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                var buffer = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer.AsSpan(0, read));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Absent or being written: counts as empty this tick.
            }
            hash.AppendData([0]);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
