using System.Collections.Concurrent;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's record of the repos GitHub said have issues disabled (#1763), by GitHub <c>owner/name</c>. One record for every reader of a repo's issues
/// (the follow-up sweep, the design mirror), so what one learns the others use and none copies the text GitHub answers with.
/// Lock-free: a dictionary of when the answer came.
/// </summary>
public sealed class IssuesOff(TimeProvider time)
{
    /// <summary>
    /// How long a repo GitHub says has issues disabled is left unread. Such a repo answered so at every sweep, 48 failed reads and
    /// 48 error lines a day each (cache-apt-pkgs-action, FreeTypeBindings and sofa-c-mirror on DE1, 2026-11-30; DrawboardLtd/SdlVulkanRenderer
    /// on SE1: 348 failed gh issue lists in 4 days, #1763), and a repo turns its issues on rarely; a day later it is asked again.
    /// </summary>
    public TimeSpan For { get; init; } = TimeSpan.FromDays(1);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _off = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True while the answer for <paramref name="repo"/> is younger than <see cref="For"/>.</summary>
    public bool IsOff(string repo) => _off.TryGetValue(repo, out var at) && time.GetUtcNow() - at < For;

    /// <summary>Marks <paramref name="repo"/> off and returns true when <paramref name="message"/> is GitHub's answer that issues are disabled; false, and no mark, otherwise.</summary>
    public bool Noted(string repo, string message)
    {
        if (!message.Contains("has disabled issues", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        _off[repo] = time.GetUtcNow();
        return true;
    }
}
