using System.Diagnostics;

namespace Pilot.Gui.Tests;

/// <summary>
/// A bounded wait for a child's exit in Pilot.Gui.Tests (#1516, PIL1511:R2.3), which does not reference Pilot.Node and so cannot use its shared helper.
/// The wait has a deadline of its own; a child still running when it passes has its whole tree killed and the test fails naming the command.
/// </summary>
internal static class BoundedExit
{
    /// <summary>The deadline for one child's exit: well above a slow start of pilot-gui, under the 30 s ceiling a test wait keeps.</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    internal static async Task WaitAsync(Process process, string command, CancellationToken cancellationToken, TimeSpan? max = null)
    {
        var limit = max ?? Budget;
        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(limit, cancellationToken);
        }
        catch (TimeoutException)
        {
            Kill(process);
            throw new TimeoutException($"'{command}' did not exit within {limit.TotalSeconds:0} s; its process tree was killed.");
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone: nothing to kill.
        }
    }
}
