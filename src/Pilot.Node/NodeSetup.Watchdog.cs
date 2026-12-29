using System.Diagnostics;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>The setup row of #2240: the node has a logon entry, and whether a watchdog lives to start it again when it dies.</summary>
public sealed partial class NodeSetup
{
    public const string WatchdogKey = "watchdog";

    private readonly Lock _watchdogStart = new();

    /// <summary>The process table a live watchdog is looked for in; a test gives a fake one.</summary>
    public IProcessTable Processes { get; init; } = OsProcessTable.Instance;

    /// <summary>Starts a program with these arguments, windowless and outliving the node; false when it did not start. A test replaces it, so none starts.</summary>
    public Func<string, IReadOnlyList<string>, bool> StartDetached { get; init; } = StartOutlivingTheNode;

    // The logon entry's node and options, when this node is one a watchdog can be asked of: a current Run entry for its own socket.
    private (string NodePath, IReadOnlyList<string> Args)? WatchdogEntry() =>
        RunKeyApplies && NodeEntry() is { } entry && Autostart.RunEntryIsCurrent(entry)
            && Autostart.ParseWindowsCommand(entry) is { } parsed && WatchdogFinder.ResolvesTo(parsed.Args, options.SocketPath)
            ? (parsed.NodePath, parsed.Args)
            : null;

    /// <summary>What the process table says of this node's watchdog; null when none is asked for (off Windows, no current entry for this socket).</summary>
    internal WatchdogSighting? Watchdog() => WatchdogEntry() is null ? null : WatchdogFinder.Find(Processes, options.SocketPath);

    // No row when it does not apply, and none when the table cannot say.
    private SetupCheck? WatchdogCheck()
    {
        const string Title = "Node restarts when it dies";
        return Watchdog() switch
        {
            { Presence: WatchdogPresence.Alive, Pid: var pid } => new SetupCheck { Key = WatchdogKey, Title = Title, Ok = true, Line = $"a watchdog (pid {pid}) starts the node again when it dies" },
            { Presence: WatchdogPresence.Absent } => new SetupCheck { Key = WatchdogKey, Title = Title, Ok = false, Line = "no watchdog runs: a node that dies stays down until the next logon", Fix = "Start the watchdog" },
            _ => null,
        };
    }

    // The entry's own node and options, as the logon would start them. One at a time, so two presses start one.
    private string? StartWatchdog()
    {
        lock (_watchdogStart)
        {
            if (WatchdogEntry() is not { } entry)
            {
                return "no current logon entry starts this node, so there is no watchdog to start: fix Starts at logon first";
            }
            var found = WatchdogFinder.Find(Processes, options.SocketPath);
            return found.Presence switch
            {
                WatchdogPresence.Alive => $"a watchdog runs already (pid {found.Pid})",
                WatchdogPresence.Unknown => "a pilot-node process cannot be read, so whether a watchdog runs already is not known: none was started",
                _ => StartDetached(entry.NodePath, [Autostart.WatchdogArgument, "--", .. entry.Args]) ? null : $"the watchdog could not be started from {entry.NodePath}",
            };
        }
    }

    // Broken away from any job the node is in and in a process group of its own, so the node's end takes it nowhere; no handle of the node's is inherited.
    private static bool StartOutlivingTheNode(string program, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo(program);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        // Seen like every other start (#933), so a unit test that reaches it fails instead of starting a watchdog.
        ProcessStarts.Observe(SetupStartKind, start);
        return OperatingSystem.IsWindows() && BreakawayStart.TryStart(program, args, out _);
    }
}
