using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Pilot.Contracts;

/// <summary>
/// Keeps the process number (pid) of whatever started a process taken for as long as that process runs (#2299). Git Bash's <c>kill</c> and
/// <c>timeout</c> pick a tree by parent number alone, so a number freed by an ended starter and handed to a stranger would make the
/// starter's children look like the stranger's, and they would be ended with it. Windows does not hand a number on while any handle to its
/// process is open, even one to an ended process. Windows only: everything here does nothing elsewhere. Nothing here throws, so no start fails
/// because of it.
/// <para>
/// The starter's side is <see cref="KeepIn(nint, nint)"/>, which puts a handle to itself into the child. The started process's side is
/// <see cref="Hold"/> and <see cref="KeepOwnParent"/>, for a starter that did not.
/// </para>
/// </summary>
public static class StarterNumber
{
    private const uint Synchronize = 0x00100000;
    private const uint QueryLimitedInformation = 0x00001000;

    /// <summary>What a handle that only holds a number needs: <c>SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION</c>.</summary>
    public const uint Access = Synchronize | QueryLimitedInformation;

    // Handles kept for the rest of this process, so the garbage collector never closes one.
    private static readonly List<SafeProcessHandle> Held = [];
    private static readonly Lock Gate = new();

    /// <summary>
    /// Puts a handle to <paramref name="starter"/> (this process when 0) into <paramref name="child"/>, not inheritable, which holds it until it
    /// exits: nothing is passed on over updates, and there is no race with the starter's end. Both are handles the caller holds.
    /// </summary>
    public static void KeepIn(nint child, nint starter = 0)
    {
        if (!OperatingSystem.IsWindows() || child == 0)
        {
            return;
        }
        var self = GetCurrentProcess();
        _ = DuplicateHandle(self, starter == 0 ? self : starter, child, out _, Access, false, 0);
    }

    /// <summary><see cref="KeepIn(nint, nint)"/> for a child just started; null, or one whose handle cannot be read, is nothing.</summary>
    public static void KeepIn(Process? child, nint starter = 0)
    {
        if (!OperatingSystem.IsWindows() || child is null)
        {
            return;
        }
        try
        {
            KeepIn(child.Handle, starter);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // It ended, or cannot be opened: there is nothing to hold the number for.
        }
    }

    /// <summary>
    /// Holds the number of the process <paramref name="pid"/> for the rest of this process (or until the caller disposes what it gets), also
    /// one that has ended while somebody else still holds it. Only a process that started no later than <paramref name="startedNoLaterThan"/>
    /// (this process's own start): a later one is a stranger that got the number. Null when nothing was held.
    /// </summary>
    public static SafeProcessHandle? Hold(int pid, DateTimeOffset? startedNoLaterThan = null)
    {
        if (!OperatingSystem.IsWindows() || pid <= 0)
        {
            return null;
        }
        // OpenProcess, not Process.GetProcessById, which refuses a process that has ended.
        var handle = OpenProcess(Access, false, pid);
        if (handle.IsInvalid
            || StartOf(handle.DangerousGetHandle()) is not { } started
            || (startedNoLaterThan?.UtcDateTime ?? StartOf(GetCurrentProcess())) is not { } limit
            || started > limit)
        {
            handle.Dispose();
            return null;
        }
        lock (Gate)
        {
            Held.Add(handle);
        }
        return handle;
    }

    /// <summary><see cref="Hold"/> for this process's own parent, which may be a release, a shell or a program that puts no handle into it.</summary>
    public static void KeepOwnParent()
    {
        if (OperatingSystem.IsWindows() && ParentPid(GetCurrentProcess()) is { } parent)
        {
            _ = Hold(parent);
        }
    }

    /// <summary>
    /// Puts a handle to <paramref name="child"/>'s own parent into it, for a child a starter that did not <see cref="KeepIn(nint, nint)"/>
    /// started. The parent's number must still be the parent's: a process there that started after the child is a stranger.
    /// </summary>
    public static void KeepParentIn(Process child)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            var handle = child.Handle;
            if (ParentPid(handle) is not { } parent || StartOf(handle) is not { } childStarted)
            {
                return;
            }
            using var held = OpenProcess(Access, false, parent);
            if (!held.IsInvalid && StartOf(held.DangerousGetHandle()) is { } parentStarted && parentStarted <= childStarted)
            {
                KeepIn(handle, held.DangerousGetHandle());
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // It ended, or cannot be opened: there is nothing to hold the number for.
        }
    }

    /// <summary>The parent's number as Windows recorded it at the start of the process behind <paramref name="process"/>; null when it cannot be read or this is not Windows.</summary>
    public static int? ParentPid(nint process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        // PROCESS_BASIC_INFORMATION is six pointers; the last is InheritedFromUniqueProcessId.
        var info = new nint[6];
        return NtQueryInformationProcess(process, 0, info, info.Length * nint.Size, out _) == 0 ? (int)info[5] : null;
    }

    /// <summary><see cref="ParentPid(nint)"/> of this process.</summary>
    public static int? OwnParentPid() => OperatingSystem.IsWindows() ? ParentPid(GetCurrentProcess()) : null;

    // Works for an ended process too, which Process.StartTime reached through GetProcessById does not.
    private static DateTime? StartOf(nint process) =>
        GetProcessTimes(process, out var creation, out _, out _, out _) ? DateTime.FromFileTimeUtc(creation) : null;

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(nint sourceProcess, nint source, nint targetProcess, out nint target, uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int infoClass, nint[] info, int length, out int returned);
}
