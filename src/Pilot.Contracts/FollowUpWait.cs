namespace Pilot.Contracts;

/// <summary>
/// What a failed leg waits for, decided in one place (pilot #1718): the node's sweep that sends it round when its <c>--package</c> follow-ups have
/// landed and the leg view that says what it waits for read the same predicate, so the view never claims a retry the node will not make.
/// </summary>
public static class FollowUpWait
{
    /// <summary>The <c>--package</c> follow-ups of <paramref name="flight"/> that have a flight: the ones a failed leg waits for.</summary>
    public static IReadOnlyList<CrossRepoFollowUp> Made(FlightRow flight) =>
        [.. flight.RepoFollowUps.Where(u => u.Package && u.Flight is { Length: > 0 })];

    /// <summary>
    /// Whether the node's sweep will send <paramref name="leg"/> round once every follow-up has landed: it is failed, it failed at or after the earliest
    /// follow-up was recorded (a failure before it did not wait for it), and the node has not gone it round for these landings already.
    /// </summary>
    public static bool Waiting(FlightRow flight, LegRow leg)
    {
        var made = Made(flight);
        return made.Count > 0
            && leg.State == LegState.Failed
            && leg.FinishedAt is { } at && at >= made.Min(u => u.At)
            && made.Any(u => u.Resumed is null);
    }

    /// <summary>Whether the node has sent <paramref name="leg"/> round for these landings and it is on its way again (planned or flying with a go-around behind it).</summary>
    public static bool Restarted(FlightRow flight, LegRow leg) =>
        leg.State is LegState.Planned or LegState.Flying && leg.GoArounds > 0 && Made(flight).Any(u => u.Resumed is not null);
}
