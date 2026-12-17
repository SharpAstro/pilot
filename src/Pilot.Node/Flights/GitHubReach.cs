using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// Whether the node can reach GitHub (#1934): since when a gh call has failed with no answer from GitHub at all, and when one last ended
/// well. A network drop is not a refusal and not a rate limit, so a caller that sees it asks again later and rings nobody. Lock-free: one
/// immutable snapshot, written whole, as <see cref="GhBudget"/> is.
/// </summary>
/// <remarks>The one reader of such a text is <see cref="IsUnreachable"/>; no caller matches those words itself.</remarks>
public sealed partial class GitHubReach(TimeProvider time)
{
    /// <summary>How long a step may come back unreachable while GitHub answers other calls before it counts as a miss, and how long an outage goes on before the node says so on a card (#1934).</summary>
    public static readonly TimeSpan LongOutage = TimeSpan.FromMinutes(15);

    /// <summary>The first failure with no answer after it, else null; and when a gh call last ended with exit 0, null before any.</summary>
    public sealed record Snapshot(DateTimeOffset? DownSince, DateTimeOffset? AnsweredAt);

    private Snapshot _now = new(null, null);

    /// <summary>The latest snapshot.</summary>
    public Snapshot Current => Volatile.Read(ref _now);

    /// <summary>The first failure with no answer after it, null while GitHub answers (or before any call).</summary>
    public DateTimeOffset? DownSince => Current.DownSince;

    /// <summary>When the last gh call that ended with exit 0 ended; null before any.</summary>
    public DateTimeOffset? AnsweredAt => Current.AnsweredAt;

    /// <summary>Whether the last word was a failure with no answer (GitHub cannot be reached now).</summary>
    public bool IsDown => DownSince is not null;

    /// <summary>Reads a finished gh call: exit 0 is an answer; a failure that is unreachable starts the outage; any other failure still came from GitHub, so it ends one.</summary>
    public void Saw(int exit, string said)
    {
        var at = time.GetUtcNow();
        if (exit == 0)
        {
            Volatile.Write(ref _now, new Snapshot(null, at));
        }
        else if (IsUnreachable(said))
        {
            var s = Current;
            Volatile.Write(ref _now, s with { DownSince = s.DownSince ?? at });
        }
        else if (said.Trim().Length > 0)
        {
            // GitHub (or gh) said something that is not a network failure: GitHub was reached.
            Volatile.Write(ref _now, Current with { DownSince = null });
        }
    }

    private static readonly string[] Texts =
    [
        "error connecting to", "no such host", "could not resolve host", "unable to resolve host", "temporary failure in name resolution",
        "connection refused", "actively refused", "connection reset", "forcibly closed", "unreachable network", "network is unreachable",
        "failed to connect to", "dial tcp", "i/o timeout", "tls handshake timeout", "connectex", "wsarecv", "connection timed out",
        "a connection attempt failed", "gh timed out", "no route to host", "context deadline exceeded", "unexpected eof",
    ];

    [GeneratedRegex(@"\bHTTP [1-5]\d\d\b", RegexOptions.IgnoreCase)]
    private static partial Regex HttpAnswer();

    /// <summary>
    /// Whether a text only says GitHub could not be reached (gh's, git's, ssh's or Windows' words for a name that did not resolve, a refused,
    /// reset or timed-out connection, or the node's own "gh timed out"). A text with an HTTP status or a rate limit is GitHub's own answer,
    /// so it is not one.
    /// </summary>
    public static bool IsUnreachable(string said)
    {
        if (said.Length == 0 || GhBudget.IsRefusal(said) || HttpAnswer().IsMatch(said))
        {
            return false;
        }
        foreach (var text in Texts)
        {
            if (said.Contains(text, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
