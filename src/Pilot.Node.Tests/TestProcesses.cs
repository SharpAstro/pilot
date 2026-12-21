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
            return KillTree(process, knownBy, entireProcessTree);
        }
        catch (Exception ex) when (IsGone(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// As <see cref="KillTree(int, DateTimeOffset, bool)"/> for a process the test holds open: while the handle is held the pid
    /// cannot be handed to another process, so a test that opens its stand-in at once has no window at all. The wait for the exit is
    /// bounded (10 s) and a tree member that is already gone (an AggregateException from the tree kill) is no failure.
    /// </summary>
    public static bool KillTree(Process process, DateTimeOffset knownBy, bool entireProcessTree = true)
    {
        try
        {
            if (process.StartTime > knownBy + ProcessIdentity.Tolerance)
            {
                return false;
            }

            process.Kill(entireProcessTree);
            process.WaitForExit(WaitBound);
            return true;
        }
        catch (Exception ex) when (IsGone(ex))
        {
            return false;
        }
    }

    /// <summary>Opens <paramref name="pid"/> and holds it, or null when no process is there; the caller disposes it.</summary>
    public static Process? Hold(int pid)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            try
            {
                // GetProcessById opens nothing; reading SafeHandle opens the kernel handle that keeps the pid from being handed on.
                _ = process.SafeHandle;
                return process;
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (IsGone(ex))
        {
            return null;
        }
    }

    /// <summary>Whether the live process at <paramref name="pid"/> is still the one learned by <paramref name="knownBy"/> (a later start is a reuse of the pid).</summary>
    public static bool IsStillTheProcess(int pid, DateTimeOffset knownBy)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.StartTime <= knownBy + ProcessIdentity.Tolerance;
        }
        catch (Exception ex) when (IsGone(ex))
        {
            return false;
        }
    }

    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(10);

    private static bool IsGone(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or Win32Exception or AggregateException;
}
