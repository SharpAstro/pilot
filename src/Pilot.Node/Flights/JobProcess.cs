using System.ComponentModel;
using System.Diagnostics;

namespace Pilot.Node.Flights;

/// <summary>
/// A job's process as the node holds it: not a child it reads pipes of, but a pid and the time that process started, which
/// a cancel, a timeout or a later node finds it by. <see cref="Child"/> is the process object when this node started it
/// (<see cref="DetachedShell"/> starts it through Node.Lib's <c>DetachedProcess</c>, whose <c>Process</c> this is; on Linux holding it reaps it, so a killed wrapper does not stay a zombie that
/// looks alive); null for one found again.
/// </summary>
public sealed record JobProcess(int Pid, DateTimeOffset StartedAt, Process? Child = null)
{
    /// <summary>What answers for a process that is not a real one the node holds (a test's in-memory launcher); null for a real process.</summary>
    public IJobProcessProbe? Probe { get; init; }


    /// <summary>Whether it is still running: its pid is alive and is the process that started then, not another that took the pid.</summary>
    public bool IsAlive()
    {
        if (Probe is { } probe)
        {
            return probe.IsAlive();
        }
        if (Child is { } child)
        {
            try
            {
                return !child.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
        using var found = Find();
        return found is not null;
    }

    /// <summary>Kills the process and everything it started, when it is the one that started at <see cref="StartedAt"/>; gone already is nothing.</summary>
    public void Kill()
    {
        if (Probe is { } probe)
        {
            probe.Kill();
            return;
        }
        try
        {
            if (Child is { } child)
            {
                child.Kill(entireProcessTree: true);
            }
            else if (Find() is { } found)
            {
                using (found)
                {
                    found.Kill(entireProcessTree: true);
                }
            }
        }
        catch (Exception ex) when (IsGoneAlready(ex))
        {
            // Gone already.
        }
    }

    /// <summary>
    /// Whether <paramref name="ex"/>, thrown by a kill, says only that the process (or one under it) was gone already. A tree kill
    /// (<c>Kill(entireProcessTree: true)</c>) reports a member that exited between its enumeration and its kill as an
    /// <see cref="AggregateException"/> around that member's <see cref="Win32Exception"/> ("The handle is invalid"), which a filter on the
    /// bare kinds let escape: a cancel then threw, and dropped PRs #1841 and #1847 from the merge queue in LongJobRingTests (#1842).
    /// </summary>
    internal static bool IsGoneAlready(Exception ex) => ex switch
    {
        InvalidOperationException or Win32Exception or NotSupportedException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(IsGoneAlready),
        _ => false,
    };

    /// <summary>The live process of this pid, when it started when the row says; null when there is none or it is another's.</summary>
    private Process? Find()
    {
        Process process;
        try
        {
            process = Process.GetProcessById(Pid);
        }
        catch (ArgumentException)
        {
            return null;
        }
        try
        {
            if (!process.HasExited && ProcessIdentity.SameStart(new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero), StartedAt))
            {
                return process;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Gone while it was looked at.
        }
        process.Dispose();
        return null;
    }
}
