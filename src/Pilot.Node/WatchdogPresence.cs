using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>Whether a watchdog of this node's socket lives. <see cref="Unknown"/> is a pilot-node process whose command line cannot be read: it may be one, so nothing is said.</summary>
internal enum WatchdogPresence
{
    Alive,
    Absent,
    Unknown,
}

/// <summary>What <see cref="WatchdogFinder.Find"/> saw; <paramref name="Pid"/> is the watchdog's when <see cref="WatchdogPresence.Alive"/>.</summary>
internal readonly record struct WatchdogSighting(WatchdogPresence Presence, int? Pid = null);

/// <summary>
/// Finds a live watchdog in the process table (#2240): a <c>pilot-node</c> process with the argument <see cref="Autostart.WatchdogArgument"/> whose node
/// options resolve to the socket. The table, never a file or a lock the watchdog writes: a watchdog runs on through updates on its old code and would
/// write none, so every updated node would raise a false alarm.
/// </summary>
internal static class WatchdogFinder
{
    public static WatchdogSighting Find(IProcessTable table, string socketPath)
    {
        var unknown = false;
        foreach (var entry in table.Snapshot())
        {
            if (!IsNodeProgram(entry.Name))
            {
                continue;
            }
            if (table.LineOf(entry.Pid) is not { Length: > 0 } line)
            {
                unknown = true;
            }
            else if (IsWatchdogFor(Autostart.SplitWindowsCommand(line), socketPath))
            {
                return new WatchdogSighting(WatchdogPresence.Alive, entry.Pid);
            }
        }
        return new WatchdogSighting(unknown ? WatchdogPresence.Unknown : WatchdogPresence.Absent);
    }

    /// <summary>Whether node options name this socket: <c>--node-socket</c>, else the one a node resolves with none named.</summary>
    public static bool ResolvesTo(IReadOnlyList<string> words, string socketPath)
    {
        string? named = null;
        for (var i = 0; i < words.Count; i++)
        {
            if (words[i] == "--node-socket" && i + 1 < words.Count)
            {
                named = words[i + 1];
            }
            else if (words[i].StartsWith("--node-socket=", StringComparison.Ordinal))
            {
                named = words[i]["--node-socket=".Length..];
            }
        }
        return SamePath(NodeSocket.Resolve(named), socketPath);
    }

    public static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsNodeProgram(string name) =>
        name.Equals("pilot-node.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("pilot-node", StringComparison.Ordinal);

    // The first word is the program; the watchdog's argument stands before the "--" that opens the node's options.
    private static bool IsWatchdogFor(IReadOnlyList<string> words, string socketPath) =>
        words.Skip(1).TakeWhile(w => w != "--").Contains(Autostart.WatchdogArgument) && ResolvesTo(words, socketPath);
}
