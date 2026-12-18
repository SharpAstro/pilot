using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>The reach widening of a leg's check at finish (#1635 item 1), kept apart so the finish file stays under its size limit.</summary>
public sealed partial class LegCommander
{
    /// <summary>
    /// The check widened to the test projects the flight's change reaches, and what it left to CI as a note for the done report.
    /// The diff is read off the lock; a failed or unreadable one widens nothing and is no error.
    /// </summary>
    private async Task<(string Check, string? Note)> ReachAsync(FlightRow flight, string check, CancellationToken cancellationToken)
    {
        var diffText = await OffLockAsync(null, async () => await git.RunAsync(["diff", "-U0", "--no-color", $"{flight.Base}...HEAD"], flight.Worktree, cancellationToken) is { Ok: true } d ? d.Output : "");
        if (diffText.Length == 0) { return (check, null); }
        var reached = await OffLockAsync(null, () => Task.Run(() => CheckReach.Widen(check, flight.Worktree, diffText), cancellationToken));
        return (reached.Check, reached.LeftToCi.Count > 0 ? "left to CI by the reach widening: " + string.Join("; ", reached.LeftToCi) : null);
    }
}
