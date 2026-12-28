using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>A process as the last listing gave it to a session.</summary>
/// <param name="Name">The session's name.</param>
/// <param name="ListedAt">When the listing that gave it the id returned.</param>
/// <param name="SessionId">Its Claude Code id, which its hooks post under.</param>
public sealed record ListedSession(int Pid, string Name, DateTimeOffset ListedAt, string SessionId = "");

/// <summary>
/// Which listed session a process is. An id alone does not say: once a process ends, Windows hands its id to another. So a process is a session's only where it is Claude Code and had started by the time the listing named it.
/// </summary>
public static class SessionProcesses
{
    /// <summary>The listed session that <paramref name="entry"/> is the process of; null where it is none's.</summary>
    public static ListedSession? Of(IProcessTable table, ProcessEntry entry, IEnumerable<ListedSession> sessions) =>
        sessions.Where(s => s.Pid == entry.Pid).MaxBy(s => s.ListedAt) is { } listed
        // A start that is not known is nobody's to vouch for; Linux tells one only to about a second.
        && table.StartOf(entry.Pid) is { } start && start <= listed.ListedAt + ProcessIdentity.Tolerance
        && IsClaudeCode(entry, table.DetailsOf(entry.Pid)?.CommandLine)
            ? listed
            : null;

    // By its name, as everywhere here. On Linux its own installer names it after its version, and the one that npm installs runs as node, so what it runs counts too: the program and the script, never what follows, which can be a prompt.
    public static bool IsClaudeCode(ProcessEntry entry, string? line) =>
        entry.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
        || line is { Length: > 0 } && StrayFinder.SplitArgs(line).Take(2).Select(a => a.Replace('\\', '/'))
            .Any(a => a.Contains("/claude/versions/", StringComparison.Ordinal) || a.Contains("/@anthropic-ai/claude-code/", StringComparison.Ordinal)
                || a.Contains("/@anthropic-ai/claude-agent-sdk/", StringComparison.Ordinal));
}
