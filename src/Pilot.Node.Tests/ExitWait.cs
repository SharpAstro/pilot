using System.Diagnostics;
using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

/// <summary>
/// The one way a Pilot.Node.Tests test waits for a real child's exit (#1516, PIL1511:R2.3): through the node's shared
/// <see cref="ProcessContainment.WaitForExitAsync(Process, TimeSpan, TimeProvider, CancellationToken, bool)"/>, with a deadline of its own under WaitBudgetTests' 30 s.
/// A child still running when the deadline passes has its whole tree killed and the test fails naming the command, so a held exit
/// can never hang the host until the blame timeout and never leaves a process behind.
/// </summary>
internal static class ExitWait
{
    /// <summary>The deadline for one child's exit: well above a slow Windows process start, under WaitBudgetTests' 30 s ceiling.</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    /// <summary>Waits for <paramref name="process"/> to exit within <paramref name="max"/> (default <see cref="Budget"/>); on a timeout kills its tree and throws naming <paramref name="command"/>.</summary>
    internal static async Task ForAsync(Process process, string command, CancellationToken cancellationToken, TimeSpan? max = null)
    {
        var limit = max ?? Budget;
        if (!await ProcessContainment.WaitForExitAsync(process, limit, TimeProvider.System, cancellationToken))
        {
            throw new TimeoutException($"'{command}' did not exit within {limit.TotalSeconds:0} s; its process tree was killed.");
        }
    }
}
