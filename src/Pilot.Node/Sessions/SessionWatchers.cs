using Pilot.Node.Flights;

namespace Pilot.Node.Sessions;

/// <summary>A process under a session's: its id, program name and start (the start tells it from a later process that reuses the id).</summary>
public readonly record struct SessionWatcher(int Pid, string Name, DateTimeOffset Start);

/// <summary>
/// The background shells (watch scripts, loops) a session left under its process (#870). The node reads the descendants of a
/// session's process before it stops it, and once the stop is confirmed ends each that still lives with the same start, so a
/// watcher loop does not outlive its session. <see cref="Flights.StraySweep"/> still catches what this misses, minutes later.
/// Nothing here throws past the stop: a table that cannot be read ends nothing.
/// Windows hands an ended process id out again while older processes still carry it as their parent id, so a child counts only
/// when its start reads and is not before its parent's (no tolerance, as in <see cref="Flights.StrayFinder"/>), and a Claude Code
/// daemon or pty host is never taken. DE1, 2026-12-25 (#2144): a stop killed the daemon, a day older than the session, and every
/// background session with it.
/// </summary>
public sealed class SessionWatchers(IProcessTable table)
{
    /// <summary>
    /// The descendants of <paramref name="pid"/> now, with their starts. Empty when there are none to take, when the table or the
    /// start of <paramref name="pid"/> cannot be read, or when <paramref name="pid"/> is itself a Claude Code daemon or pty host
    /// (a claude whose command line cannot be read counts as one).
    /// </summary>
    public IReadOnlyList<SessionWatcher> Capture(int pid)
    {
        try
        {
            var entries = table.Snapshot();
            var children = entries.ToLookup(e => e.ParentPid);
            var found = new List<SessionWatcher>();
            if (table.StartOf(pid) is not { } rootStart || entries.Any(e => e.Pid == pid && IsDaemonOrHost(e.Pid, e.Name)))
            {
                return found;
            }
            var seen = new HashSet<int> { pid };
            var queue = new Queue<(int Pid, DateTimeOffset Start)>();
            queue.Enqueue((pid, rootStart));
            while (queue.Count > 0)
            {
                var parent = queue.Dequeue();
                foreach (var child in children[parent.Pid])
                {
                    if (seen.Add(child.Pid) && table.StartOf(child.Pid) is { } start && start >= parent.Start && !IsDaemonOrHost(child.Pid, child.Name))
                    {
                        found.Add(new SessionWatcher(child.Pid, child.Name, start));
                        queue.Enqueue((child.Pid, start));
                    }
                }
            }
            return found;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>Kills each captured process that still lives with the start it was captured with, never one whose id was reused and never a daemon or pty host; returns what it ended.</summary>
    public IReadOnlyList<SessionWatcher> EndSurvivors(IReadOnlyList<SessionWatcher> captured)
    {
        var ended = new List<SessionWatcher>();
        foreach (var watcher in captured)
        {
            try
            {
                if (table.StartOf(watcher.Pid) is { } start && start == watcher.Start && !IsDaemonOrHost(watcher.Pid, watcher.Name))
                {
                    table.Kill(watcher.Pid);
                    ended.Add(watcher);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Gone or refused: the stray sweep finds what is left.
            }
        }
        return ended;
    }

    // Judged by the first arguments only, since a session's prompt can hold the same words, and not by the program's name, which on
    // Linux may be the version. A claude whose command line cannot be read may be either, so it counts as one.
    private bool IsDaemonOrHost(int pid, string name)
    {
        if (table.DetailsOf(pid)?.CommandLine is not { Length: > 0 } commandLine)
        {
            return name.StartsWith("claude", StringComparison.OrdinalIgnoreCase);
        }
        return StrayFinder.SplitArgs(commandLine) is [_, "daemon", "run", ..] or [_, "--bg-pty-host", ..];
    }

    /// <summary>The node.log line for an end: <c>watchers: ended 2 of Name: sh 12, sleep 13</c>.</summary>
    public static string Line(string session, IReadOnlyList<SessionWatcher> ended) =>
        $"watchers: ended {ended.Count} of {session}: {string.Join(", ", ended.Select(w => $"{w.Name} {w.Pid}"))}";
}
