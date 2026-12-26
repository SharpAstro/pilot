using System.Globalization;
using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The time a leg has flown: the sum over its rounds, the awake time and the slept time apart, and how many rounds it was.
/// </summary>
public readonly record struct TimeFlown(TimeSpan Awake, TimeSpan Slept, int Rounds)
{
    /// <summary>The awake sum in words, followed by <c>(slept 2 h)</c> when a sleep fell in a round, as <see cref="AwakeTime.Say"/> writes it.</summary>
    public string Say(Func<TimeSpan, string> say) => Slept >= TimeSpan.FromMinutes(1) ? $"{say(Awake)} (slept {say(Slept)})" : say(Awake);
}

/// <summary>
/// A leg that has gone round too often or flown too long is stale (#752 want 5): past <see cref="MostGoArounds"/> go-arounds or
/// <see cref="MostFlying"/> flown, summed over its rounds (#2172). The card the leg watch raises for it carries a table of the leg's
/// check runs, so the cause shows without the job logs: job, start, duration, result, and what failed with whether it was the flight's.
/// </summary>
public static class StaleLegs
{
    /// <summary>A leg is stale once it is past this many go-arounds (so at the third).</summary>
    public const int MostGoArounds = 2;

    /// <summary>A leg is stale once its rounds add up to more than this. Time it was done, in review, held, grounded or planned is not flown.</summary>
    public static readonly TimeSpan MostFlying = TimeSpan.FromHours(6);

    /// <summary>
    /// The time the leg has flown: its ended rounds (<see cref="LegRow.Rounds"/>) and, while it flies, the one in the air, less the
    /// spans its flight was on hold (<see cref="LegRow.Grounded"/>).
    /// </summary>
    public static TimeFlown Flown(LegRow leg, DateTimeOffset now, IReadOnlyList<SleptSpan>? slept = null)
    {
        var awake = TimeSpan.Zero;
        var asleep = TimeSpan.Zero;
        var rounds = 0;
        void Add(DateTimeOffset from, DateTimeOffset to)
        {
            // What is left of the round once the holds are cut out of it, so a sleep during a hold is not taken out twice.
            List<(DateTimeOffset From, DateTimeOffset To)> pieces = [(from, to)];
            foreach (var hold in leg.Grounded)
            {
                pieces = [.. pieces.SelectMany(p => new[] { (From: p.From, To: Earlier(p.To, hold.From)), (From: Later(p.From, hold.To), To: p.To) }).Where(p => p.To > p.From)];
            }
            foreach (var piece in pieces)
            {
                awake += AwakeTime.Between(piece.From, piece.To, slept);
                asleep += AwakeTime.SleptIn(piece.From, piece.To, slept);
            }
            rounds++;
        }

        foreach (var round in leg.Rounds)
        {
            Add(round.From, round.To);
        }
        if (leg is { State: LegState.Flying, StartedAt: { } started })
        {
            Add(started, now);
        }
        return new TimeFlown(awake, asleep, rounds);
    }

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>Why the leg is stale, or null when it is under both limits.</summary>
    public static string? Why(LegRow leg, DateTimeOffset now, IReadOnlyList<SleptSpan>? slept = null)
    {
        if (leg.GoArounds > MostGoArounds)
        {
            return $"it is at go-around {leg.GoArounds}";
        }
        // Awake time only (#1889): a sleep does not make a leg stale.
        var flown = Flown(leg, now, slept);
        if (flown.Awake <= MostFlying)
        {
            return null;
        }
        return flown.Rounds <= 1
            ? $"it has been flying {flown.Say(Waited.Say)} since it started"
            : $"it has flown {flown.Say(Waited.Say)} in {flown.Rounds} rounds";
    }

    /// <summary>
    /// The table of a leg's check jobs, oldest first, one row each: id, start, duration, result, and the failing tests, each marked
    /// <c>the flight's</c> or <c>not this flight's</c> by <see cref="UnrelatedFailures"/>. <paramref name="changed"/> is the flight's
    /// changed files (null when they could not be read, so a failure is then the flight's, as it is for the finish). With
    /// <paramref name="readLogs"/> false nothing is read from disk (the stale reading is pure), so a job's failure is its first failed test.
    /// </summary>
    public static string Table(IEnumerable<JobRow> jobs, IReadOnlyList<string>? changed, string check, bool readLogs = true)
    {
        var classes = changed is null ? null : UnrelatedFailures.ClassesOf(changed);
        var names = UnrelatedFailures.FilterNames(check);
        var inv = CultureInfo.InvariantCulture;
        var text = new StringBuilder("job | started | duration | result | failed\n");
        foreach (var job in jobs.OrderBy(j => j.StartedAt))
        {
            var duration = job.EndedAt is not null ? job.RanWords(job.EndedAt.Value) : "running";
            var result = job.State switch
            {
                JobState.Succeeded => "passed",
                JobState.Failed => "failed",
                JobState.Cancelled => "cancelled",
                _ => job.State.ToString().ToLowerInvariant(),
            };
            text.Append(string.Create(inv, $"{job.Id} | {job.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm} | {duration} | {result} | {Failed(job, classes, names, readLogs)}\n"));
        }
        return text.ToString().TrimEnd();
    }

    private static string Failed(JobRow job, HashSet<string>? classes, IReadOnlyList<string> names, bool readLogs)
    {
        if (job.State != JobState.Failed)
        {
            return "";
        }
        var tests = new List<string>();
        try
        {
            if (readLogs && File.Exists(job.LogPath) && UnrelatedFailures.FailedTests(File.ReadAllText(job.LogPath)) is { } read)
            {
                tests.AddRange(read);
            }
        }
        catch (IOException)
        {
        }
        if (tests.Count == 0 && job.FirstTestFailed is { } first)
        {
            tests.Add(first);
        }
        if (tests.Count == 0)
        {
            return job.FirstBuildError is { } error ? $"build: {error} (the flight's)" : $"{job.Error ?? "no failed test read"} (the flight's)";
        }
        return string.Join("; ", tests.Select(t => $"{t} ({(classes is null || UnrelatedFailures.IsFlights(t, classes, names) ? "the flight's" : "not this flight's")})"));
    }
}
