namespace Pilot.Contracts;

/// <summary>
/// What a failed leg waits for, decided in one place (pilot #1718): the node's sweep that sends it round when its <c>--package</c> follow-ups have
/// landed and the leg view that says what it waits for read the same predicate, so the view never claims a retry the node will not make.
/// </summary>
public static class FollowUpWait
{
    /// <summary>Who the node's sweep sends a leg round as (the go-around's <see cref="GoAroundReason.By"/>): what <see cref="Restarted"/> reads to tell the node's restart from a person's.</summary>
    public const string NodeWho = "node";

    /// <summary>The <c>--package</c> follow-ups of <paramref name="flight"/> that have a flight: the ones a failed leg waits for.</summary>
    public static IReadOnlyList<CrossRepoFollowUp> Made(FlightRow flight) =>
        [.. flight.RepoFollowUps.Where(u => u.Package && u.Flight is { Length: > 0 })];

    /// <summary>
    /// Whether the node's sweep will send <paramref name="leg"/> round once every follow-up has landed: it is failed, it failed at or after the earliest
    /// follow-up was recorded (a failure before it did not wait for it), and the sweep has not yet looked at the flight for these landings
    /// (<see cref="CrossRepoFollowUp.Resumed"/>).
    /// </summary>
    public static bool Waiting(FlightRow flight, LegRow leg)
    {
        var made = Made(flight);
        return made.Count > 0
            && leg.State == LegState.Failed
            && leg.FinishedAt is { } at && at >= made.Min(u => u.At)
            && made.Any(u => u.Resumed is null);
    }

    /// <summary>
    /// Whether the node sent <paramref name="leg"/> round for these landings and it is on its way again: planned or flying, and its latest go-around was
    /// the node's, at or after the sweep looked (<see cref="CrossRepoFollowUp.Resumed"/>). The stamp alone says only that the sweep looked, not that it
    /// sent this leg: a leg it skipped (failed before the follow-up was recorded) and a person then sent round is no restart of the node's.
    /// </summary>
    public static bool Restarted(FlightRow flight, LegRow leg) =>
        leg.State is LegState.Planned or LegState.Flying
        && leg.GoAroundReasons is [.., var last] && string.Equals(last.By, NodeWho, StringComparison.Ordinal)
        && Made(flight).Any(u => u.Resumed is { } looked && last.At >= looked);
}
