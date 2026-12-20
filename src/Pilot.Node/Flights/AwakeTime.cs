namespace Pilot.Node.Flights;

/// <summary>
/// Time the machine was awake between two moments (#1889): the wall-clock gap less the spans the node recorded it slept
/// (<see cref="NodeState.Slept"/>). Every age the stale, stall and quiet-time readings compare with a bound goes through here, so a
/// sleep does not read as a leg gone stale or a worker gone quiet. A clock against an outside time (a usage reset, a wait's --until)
/// stays on the wall clock and does not use this.
/// </summary>
public static class AwakeTime
{
    /// <summary>The awake time from <paramref name="from"/> to <paramref name="to"/>; never negative.</summary>
    public static TimeSpan Between(DateTimeOffset from, DateTimeOffset to, IReadOnlyList<SleptSpan>? slept)
    {
        var wall = to - from;
        if (wall <= TimeSpan.Zero || slept is not { Count: > 0 })
        {
            return wall;
        }
        var asleep = TimeSpan.Zero;
        foreach (var span in slept)
        {
            asleep += span.Overlap(from, to);
        }
        var awake = wall - asleep;
        return awake < TimeSpan.Zero ? TimeSpan.Zero : awake;
    }

    /// <summary>The time slept between the two moments.</summary>
    public static TimeSpan SleptIn(DateTimeOffset from, DateTimeOffset to, IReadOnlyList<SleptSpan>? slept) =>
        slept is not { Count: > 0 } ? TimeSpan.Zero : (to - from) - Between(from, to, slept);

    /// <summary>
    /// The awake age in words, followed by <c>(slept 2 h)</c> when a sleep fell in it: <c>5 m (slept 2 h)</c>.
    /// </summary>
    public static string Say(DateTimeOffset from, DateTimeOffset to, IReadOnlyList<SleptSpan>? slept, Func<TimeSpan, string> say)
    {
        var awake = Between(from, to, slept);
        var asleep = SleptIn(from, to, slept);
        return asleep >= TimeSpan.FromMinutes(1) ? $"{say(awake)} (slept {say(asleep)})" : say(awake);
    }
}
