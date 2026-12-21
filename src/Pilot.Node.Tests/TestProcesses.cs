using System.ComponentModel;
using System.Diagnostics;
using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

/// <summary>
/// How a test ends a process it remembers by pid only. A pid is handed to a later process once the first one is gone, and
/// .NET's Process.Kill is TerminateProcess(handle, -1): a cleanup that killed a remembered pid long after its process died ended
/// the Git Bash of a test running beside it, with exit code -1 (#1990). So the pid is opened, its start is read, and the tree is
/// killed only when that start is no later than the moment the test learned the pid (the same rule as production's
/// <see cref="ProcessIdentity"/>, #937).
/// </summary>
internal static class TestProcesses
{
    /// <summary>
    /// Kills the tree of <paramref name="pid"/> when the live process there started no later than <paramref name="knownBy"/> plus
    /// <see cref="ProcessIdentity.Tolerance"/>. A process that started later is another that took the pid and is left alone; a pid
    /// with no process, or a start that cannot be read, is no kill. Returns whether it killed.
    /// </summary>
    public static bool KillTree(int pid, DateTimeOffset knownBy, bool entireProcessTree = true)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            DateTimeOffset start = process.StartTime;
            if (start > knownBy + ProcessIdentity.Tolerance)
            {
                return false;
            }

            process.Kill(entireProcessTree);
            process.WaitForExit();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }
}
