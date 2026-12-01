using System.Text.Json;

namespace Pilot.Node.Sessions;

/// <summary>
/// What <c>~/.claude/sessions/&lt;pid&gt;.json</c> says about a live session: Claude Code's own record, which carries
/// the Remote Control id. Port of v1's <c>session_record()</c>.
/// </summary>
public sealed record SessionRecord(string? Status, string? WaitingFor, string? BridgeSessionId);

/// <summary>
/// Where a live session listens for cross-session messages, from its record and its key file: the endpoint
/// (<c>messagingSocketPath</c>), the wire's version (<c>peerProtocol</c>) and the token a sender must present first.
/// </summary>
/// <param name="Pid">The session's process.</param>
/// <param name="SessionId">The session it is, which a message names so a recycled endpoint cannot take it.</param>
/// <param name="SocketPath">A named pipe (<c>\\.\pipe\LOCAL\cc-msg-...</c>) on Windows, a unix socket elsewhere; null when the record has none.</param>
/// <param name="PeerProtocol">The version of the wire the endpoint speaks; null when the record has none.</param>
/// <param name="Token">The <c>peerToken</c> of the key file; null when there is none to read.</param>
public sealed record IntercomEndpoint(int Pid, string SessionId, string? SocketPath, int? PeerProtocol, string? Token);

/// <summary>
/// Claude Code's profile folder (<c>CLAUDE_CONFIG_DIR</c>, else <c>~/.claude</c>), read and never written: the session
/// records, the transcripts under <c>projects</c> and their subagent files.
/// </summary>
public sealed class ClaudeProfile(string root)
{
    public string Root { get; } = root;

    public static ClaudeProfile Default()
    {
        var configured = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        return new ClaudeProfile(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude")
            : configured);
    }

    /// <summary>A session id names a file, so only what a UUID or a short id is made of may become part of a path.</summary>
    public static bool IsSafeId(string id) => id.Length is > 0 and <= 80 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>The session record of process <paramref name="pid"/>, or null when there is none or it is unreadable.</summary>
    public SessionRecord? ReadSessionRecord(int pid)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(Root, "sessions", $"{pid}.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            var record = doc.RootElement;
            return record.ValueKind == JsonValueKind.Object
                ? new SessionRecord(ClaudeAgentsJson.Text(record, "status"), ClaudeAgentsJson.Text(record, "waitingFor"), ClaudeAgentsJson.Text(record, "bridgeSessionId"))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether Claude Code keeps respawn flags for the session: <c>jobs/&lt;first eight of the id&gt;/state.json</c> has a
    /// non-empty <c>respawnFlags</c>. A missing file, unreadable JSON or no flags all count as none.
    /// </summary>
    public bool HasRespawnFlags(string sessionId)
    {
        var job = sessionId.Length > 8 ? sessionId[..8] : sessionId;
        if (!IsSafeId(job))
        {
            return false;
        }
        try
        {
            using var stream = new FileStream(Path.Combine(Root, "jobs", job, "state.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("respawnFlags", out var flags)
                && flags.ValueKind switch
                {
                    JsonValueKind.Array => flags.GetArrayLength() > 0,
                    JsonValueKind.String => flags.GetString() is { Length: > 0 },
                    JsonValueKind.Object => flags.EnumerateObject().Any(),
                    _ => false,
                };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>The tempo Claude Code writes for a background job in its turn (beside <c>idle</c> and <c>blocked</c>, a question or permission).</summary>
    public const string ActiveTempo = "active";

    /// <summary>
    /// The tempo Claude Code keeps in the background job's record (<c>jobs/&lt;short id&gt;/state.json</c>): <see cref="ActiveTempo"/> while
    /// it takes a turn, <c>idle</c> between turns, <c>blocked</c> on a question. Null when there is no record or it cannot be read.
    /// </summary>
    public string? JobTempo(string sessionId)
    {
        var job = sessionId.Length > 8 ? sessionId[..8] : sessionId;
        if (!IsSafeId(job))
        {
            return null;
        }
        try
        {
            using var stream = new FileStream(Path.Combine(Root, "jobs", job, "state.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("tempo", out var tempo) && tempo.ValueKind == JsonValueKind.String
                ? tempo.GetString()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the respawn flags Claude Code keeps for the session carry the name (<c>-n</c>) and model (<c>--model</c>) that
    /// <paramref name="arguments"/>, the options the node started it with, gave. Flags on file are not always the start's: a
    /// bare resume continued SE1's watchtower as a copy whose flags were only <c>--model opus[1m]</c>, so every later resume,
    /// taken as on file, woke it unnamed on Opus (2026-10-31, 44f74bec to d4ccbfc7). The MCP config (<c>--mcp-config</c>) and a designer's
    /// guard hook (<c>--settings</c>, PIL1151) are compared too, so flags that lost either resume with the full options rather than without
    /// them. False when the flags are not a list.
    /// </summary>
    public bool RespawnFlagsCover(string sessionId, IReadOnlyList<string> arguments)
    {
        var job = sessionId.Length > 8 ? sessionId[..8] : sessionId;
        if (!IsSafeId(job))
        {
            return false;
        }
        string[] flags;
        try
        {
            using var stream = new FileStream(Path.Combine(Root, "jobs", job, "state.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("respawnFlags", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return false;
            }
            flags = [.. list.EnumerateArray().Select(f => f.ValueKind == JsonValueKind.String ? f.GetString() ?? "" : "")];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
        // Flags on file from before the lean config carry no MCP config: such a session is resumed with the full options.
        if (arguments.Contains("--strict-mcp-config") && !flags.Contains("--strict-mcp-config"))
        {
            return false;
        }
        foreach (var option in (string[])["-n", "--model", "--mcp-config", "--settings"])
        {
            var at = arguments.ToList().IndexOf(option);
            if (at < 0 || at + 1 >= arguments.Count)
            {
                continue;
            }
            var value = arguments[at + 1];
            if (!flags.Where((f, i) => f == option && i + 1 < flags.Length && flags[i + 1] == value).Any())
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The intercom endpoint of the live session <paramref name="sessionId"/>: the record under <c>sessions</c> that names it
    /// and whose process runs (the newest, when a resume left more), with the token of its <c>&lt;pid&gt;.&lt;hash&gt;.key</c>
    /// file. Null when no live process has the session.
    /// </summary>
    public IntercomEndpoint? FindIntercom(string sessionId)
    {
        var folder = Path.Combine(Root, "sessions");
        IntercomEndpoint? best = null;
        long bestAt = long.MinValue;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
            {
                if (!int.TryParse(Path.GetFileNameWithoutExtension(file), out var pid))
                {
                    continue;
                }
                try
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(stream);
                    var record = doc.RootElement;
                    if (record.ValueKind != JsonValueKind.Object || ClaudeAgentsJson.Text(record, "sessionId") != sessionId || !IsRunning(pid))
                    {
                        continue;
                    }
                    var at = record.TryGetProperty("updatedAt", out var updated) && updated.TryGetInt64(out var ms) ? ms : 0;
                    if (best is not null && at < bestAt)
                    {
                        continue;
                    }
                    var protocol = record.TryGetProperty("peerProtocol", out var version) && version.TryGetInt32(out var v) ? v : (int?)null;
                    best = new IntercomEndpoint(pid, sessionId, ClaudeAgentsJson.Text(record, "messagingSocketPath"), protocol, ReadPeerToken(folder, pid, ClaudeAgentsJson.Text(record, "pidDomain")));
                    bestAt = at;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return best;
    }

    /// <summary>
    /// The <c>peerToken</c> in <c>&lt;pid&gt;.&lt;sha256 of the socket path&gt;.key</c>. Claude Code names the file by a hash of the
    /// canonical path, which the node need not rebuild: a session has the one key it published for its own pid, the newest
    /// when a restart left more. Skipped when its <c>pidDomain</c> differs from the record's.
    /// </summary>
    private static string? ReadPeerToken(string folder, int pid, string? pidDomain)
    {
        string? token = null;
        var newest = DateTime.MinValue;
        foreach (var key in Directory.EnumerateFiles(folder, $"{pid}.*.key"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(key));
                var written = File.GetLastWriteTimeUtc(key);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && written >= newest
                    && ClaudeAgentsJson.Text(doc.RootElement, "peerToken") is { Length: > 0 } found
                    && (pidDomain is null || ClaudeAgentsJson.Text(doc.RootElement, "pidDomain") is not { } domain || domain == pidDomain))
                {
                    token = found;
                    newest = written;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }
        return token;
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>The transcript of a session, <c>projects/&lt;folder&gt;/&lt;sessionId&gt;.jsonl</c>, or null when none is there (yet).</summary>
    public string? FindTranscript(string sessionId)
    {
        if (!IsSafeId(sessionId))
        {
            return null;
        }

        var projects = Path.Combine(Root, "projects");
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(projects))
            {
                var candidate = Path.Combine(folder, sessionId + ".jsonl");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    /// <summary>The subagent transcripts of the session whose own is <paramref name="transcript"/>: <c>&lt;sessionId&gt;/subagents/agent-*.jsonl</c> beside it.</summary>
    public static IReadOnlyList<string> SubagentFiles(string transcript)
    {
        var folder = Path.Combine(Path.GetDirectoryName(transcript) ?? "", Path.GetFileNameWithoutExtension(transcript), "subagents");
        try
        {
            return Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder, "agent-*.jsonl").Order(StringComparer.Ordinal)] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
