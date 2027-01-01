namespace Pilot.Contracts;

/// <summary>
/// A flight's estimated finish of its legs (#259): the moment, the pace it rests on and the legs counted. Derived from
/// <see cref="FlightRow.CreatedAt"/>, <see cref="LegRow.StartedAt"/> and <see cref="LegRow.FinishedAt"/> alone; nothing is stored or sent.
/// </summary>
/// <param name="At">When the legs are estimated done; never before the moment it was made for.</param>
/// <param name="Pace">The mean time a done leg took, from its start to its finish.</param>
/// <param name="Done">How many legs are done.</param>
/// <param name="Total">How many legs the flight has.</param>
/// <param name="Left">How many legs are not done (planned, held and the flying one).</param>
public sealed record FlightEta(DateTimeOffset At, TimeSpan Pace, int Done, int Total, int Left);

/// <summary>
/// The one model of a flight's dates and ETA, and the words every surface shares (<c>pilot status</c>, the Flights row, the flight page),
/// so they say one thing. Moments are said by <see cref="LocalMoment.Of"/> and spans by <see cref="Waited.Coarse"/>; <c>now</c> is always
/// passed in, never read from a clock here.
/// </summary>
public static class FlightEtas
{
    /// <summary>What the basis of an ETA says it leaves out, so nobody reads it as the time to merge.</summary>
    public const string BasisScope = "legs' own time only, not waits, review or merge";

    /// <summary>
    /// The ETA of the flight's legs, or null when there is none (see <see cref="Why"/>). The rule:
    /// <list type="bullet">
    /// <item>The pace is the mean of <see cref="LegRow.FinishedAt"/> minus <see cref="LegRow.StartedAt"/> over the done legs that have both.</item>
    /// <item>The legs left are those not done: planned, held and the flying one.</item>
    /// <item>The ETA is <c>now + pace * (left - 1) + max(0, pace - how long the flying leg has flown)</c> while a leg flies, or <c>now + pace * left</c>
    /// when none does, and never before <c>now</c>.</item>
    /// <item>Only the legs' own time counts: not the waits between them, nor the review and merge after them.</item>
    /// <item>There is none for a landed (folded and moved ones are landed), on-hold, failed-leg or all-done flight, nor before a timed done leg.</item>
    /// </list>
    /// <paramref name="legs"/> may hold other flights' legs; only this flight's are read.
    /// </summary>
    public static FlightEta? Of(FlightRow flight, IReadOnlyCollection<LegRow> legs, DateTimeOffset now)
    {
        var own = Own(flight, legs);
        return Blocked(flight, own) is not null ? null : Estimate(own, now);
    }

    /// <summary>
    /// Why there is no ETA, in a few words for the flight page (<c>no leg done yet</c>, <c>a leg failed</c>, <c>on hold</c>); null when there is
    /// one, and null for a flight with nothing to estimate (landed, folded, moved, or every leg done).
    /// </summary>
    public static string? Why(FlightRow flight, IReadOnlyCollection<LegRow> legs, DateTimeOffset now)
    {
        var own = Own(flight, legs);
        if (Blocked(flight, own) is { } why)
        {
            return why.Length == 0 ? null : why;
        }
        return Estimate(own, now) is null ? "no leg done yet" : null;
    }

    /// <summary>When the flight was opened (<c>opened Mon 14 Dec 09:14</c>); the date is always said, as it is the flight's own date.</summary>
    public static string Opened(FlightRow flight, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        $"opened {At(flight.CreatedAt, now, zone, always: true)}";

    /// <summary>
    /// A leg's times: <c>started 09:14 · finished 10:02, took 48 m</c> when done, <c>started 09:14</c> while it flies (or failed or planned again
    /// with a start); null before a start. A done leg with no start says only when it finished.
    /// </summary>
    public static string? LegTimes(LegRow leg, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        LegTimeParts(leg, now, zone) switch
        {
            ({ } started, { } finished) => $"started {started} · finished {finished}",
            ({ } started, null) => $"started {started}",
            (null, { } finished) => $"finished {finished}",
            _ => null,
        };

    /// <summary>
    /// The two parts <see cref="LegTimes"/> joins, for a surface that shows them apart (the status markdown's Started and Finished cells):
    /// <c>Started</c> is the start moment, or null before a start; <c>Finished</c> is the finish moment, with <c>, took 48 m</c> when the leg has
    /// a start, and only for a done leg.
    /// </summary>
    public static (string? Started, string? Finished) LegTimeParts(LegRow leg, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        var started = leg.StartedAt is { } begun ? LocalMoment.Of(begun, now, zone) : null;
        var finished = leg.State == LegState.Done && leg.FinishedAt is { } end
            ? $"{LocalMoment.Of(end, now, zone)}{(leg.StartedAt is { } from ? $", took {Waited.Coarse(end - from)}" : "")}"
            : null;
        return (started, finished);
    }

    /// <summary>The ETA line with its basis: <c>ETA 16:40 · 2 of 4 legs done, about 48 m a leg; legs' own time only, not waits, review or merge</c>.</summary>
    public static string Line(FlightEta eta, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        $"ETA {LocalMoment.Of(eta.At, now, zone)} · {eta.Done} of {eta.Total} legs done, about {Waited.Coarse(eta.Pace)} a leg; {BasisScope}";

    /// <summary>The ETA line of the flight, or null when there is no ETA.</summary>
    public static string? LineOf(FlightRow flight, IReadOnlyCollection<LegRow> legs, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        Of(flight, legs, now) is { } eta ? Line(eta, now, zone) : null;

    private static string At(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo? zone, bool always) =>
        always ? TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Local).ToString("ddd d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : LocalMoment.Of(at, now, zone);

    private static List<LegRow> Own(FlightRow flight, IReadOnlyCollection<LegRow> legs) =>
        [.. legs.Where(l => l.Flight == flight.Code).OrderBy(l => l.Order)];

    /// <summary>The reason a flight has no ETA whatever its times (empty: nothing to estimate and nothing to say); null when it may have one.</summary>
    private static string? Blocked(FlightRow flight, List<LegRow> own)
    {
        if (flight.State == FlightState.Landed || flight.FoldedInto is not null || flight.MovedTo is not null)
        {
            return "";
        }
        if (flight.OnHold is not null)
        {
            return "on hold";
        }
        if (own.Any(l => l.State == LegState.Failed && l.PendingRound is null))
        {
            return "a leg failed";
        }
        return own.Count == 0 || own.All(l => l.State == LegState.Done) ? "" : null;
    }

    private static FlightEta? Estimate(List<LegRow> own, DateTimeOffset now)
    {
        var timed = new List<TimeSpan>();
        foreach (var leg in own)
        {
            if (leg.State == LegState.Done && leg.StartedAt is { } s && leg.FinishedAt is { } f)
            {
                timed.Add(Max(TimeSpan.Zero, f - s));
            }
        }
        if (timed.Count == 0)
        {
            return null;
        }
        var pace = TimeSpan.FromTicks((long)timed.Average(t => t.Ticks));
        var left = own.Count(l => l.State != LegState.Done);
        var done = own.Count - left;
        var flying = own.FirstOrDefault(l => l.State == LegState.Flying);
        var remaining = flying is null
            ? pace * left
            : pace * (left - 1) + Max(TimeSpan.Zero, pace - (flying.StartedAt is { } started ? Max(TimeSpan.Zero, now - started) : TimeSpan.Zero));
        return new FlightEta(now + remaining, pace, done, own.Count, left);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a >= b ? a : b;
}
