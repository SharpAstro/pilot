using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The GitHub repos (<c>owner/name</c>) the node's live interactive sessions work in, read from files only (no git process),
/// so the status line can ask for the open PRs of the repos a person is in.
/// </summary>
public static class LiveSessionRepos
{
    /// <summary>How recent a non-working session's last sign of life must be to count.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <returns>The distinct (any case), sorted repos of the sessions that count at <paramref name="now"/>.</returns>
    public static string[] Of(IEnumerable<SessionRow> sessions, DateTimeOffset now) =>
        [.. sessions
            .Where(s => Counts(s, now))
            .Select(s => RepoOfCwd(s.Cwd))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)];

    private static bool Counts(SessionRow s, DateTimeOffset now)
    {
        if (s.Kind != SessionKind.Interactive || s.Gone
            || s.State is not (SessionState.Working or SessionState.Waiting or SessionState.Idle))
        {
            return false;
        }
        if (s.State == SessionState.Working)
        {
            return true;
        }
        var latest = new[] { s.LastResponseAt, s.LastRequestAt, s.WaitingSince, s.StartedAt }.Max();
        return latest is { } at && now - at <= Window;
    }

    /// <summary>The origin's <c>owner/name</c> of the repo holding <paramref name="cwd"/>; null outside a repo, with no GitHub origin, or on an IO error.</summary>
    internal static string? RepoOfCwd(string? cwd)
    {
        if (string.IsNullOrEmpty(cwd))
        {
            return null;
        }
        try
        {
            for (var dir = new DirectoryInfo(cwd); dir is not null; dir = dir.Parent)
            {
                var dotGit = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(dotGit) || File.Exists(dotGit))
                {
                    return GitLayout.Of(dir.FullName) is { } layout ? RepoCatalog.GitHubOf(layout.CommonDir) : null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return null;
    }
}
