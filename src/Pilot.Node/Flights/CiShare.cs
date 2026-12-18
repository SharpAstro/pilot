using System.Collections.Concurrent;
using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A flight's push waits for room in the fleet's CI share (PIL987). It passes by itself: the step is asked again at the next sweep, with no miss, no
/// latch, no card and no ring (<see cref="RefusalWays.WaitsForCi"/>). <see cref="Why"/> is the keeper's words (<c>CI full (16 of 16 in use)</c>).
/// </summary>
public sealed class WaitsForCiException(string why) : FlightException(CiShare.Line(why))
{
    public string Why { get; } = why;

    /// <summary>It passes by itself, as an outage does (<see cref="MergeRefusals.Passing"/>).</summary>
    public override MergeRefusal? Refusal => MergeRefusals.Passing;
}

/// <summary>
/// PIL987: the share of GitHub's CI a flight's pushes keep to. With max-jobs auto, a push that starts a CI run (an open PR's push, a new PR, a go-around, a
/// review-notes leg) asks the keeper for the run's jobs first (<see cref="CiKeeper"/>, which never lets flights take the room of the merge queue and
/// main); with CI full it waits and goes at a later sweep. Flights waiting for room are served in priority order, then the longest waiting; a flight that
/// asked a short while ago and is not first in that order keeps the others back by one place only while it keeps asking. A fixed max-jobs never waits.
/// </summary>
public sealed class CiShare(CiKeeper keeper, TimeProvider time, Func<bool> auto)
{
    /// <summary>How long a push may wait before its line says since when.</summary>
    public static readonly TimeSpan LongWait = TimeSpan.FromHours(1);

    /// <summary>A flight that has not asked within this long is not waiting any more (its step is held, done or gone), and nobody queues behind it.</summary>
    public static readonly TimeSpan Fresh = CiCapacity.ReservationFor;

    private sealed record Waiter(int Rank, DateTimeOffset Since, DateTimeOffset Asked, string Why);

    private readonly ConcurrentDictionary<string, Waiter> _waiting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>max-jobs is auto: only then do pushes keep to the share.</summary>
    public bool Auto => auto();

    /// <summary>The flight's line for a wait: <c>waits for CI: CI full (16 of 16 in use)</c>.</summary>
    public static string Line(string why) => FlightPlaces.CiWaitsWords + why;

    /// <summary>When the flight's push began to wait and why, as last asked; null when it does not wait.</summary>
    public (DateTimeOffset Since, string Why)? WaitOf(string code) =>
        _waiting.TryGetValue(code, out var w) && time.GetUtcNow() - w.Asked < Fresh ? (w.Since, w.Why) : null;

    /// <summary>The flights waiting for room now, in the order they are served: priority, then the longest waiting.</summary>
    public IReadOnlyList<string> Queue() =>
        [.. _waiting.Where(w => time.GetUtcNow() - w.Value.Asked < Fresh).OrderBy(w => w.Value.Rank).ThenBy(w => w.Value.Since).ThenBy(w => w.Key, StringComparer.Ordinal).Select(w => w.Key)];

    /// <summary>
    /// The jobs of the workflows a push of <paramref name="branch"/> starts in <paramref name="plane"/>: on <c>push</c> (unless <paramref name="pushes"/> is off,
    /// for a head already on origin), and on <c>pull_request</c> when a PR is open or about to be; 0 when none runs.
    /// </summary>
    public static int JobsStarted(string plane, string branch, string? baseBranch, bool prOpening, bool pushes = true)
    {
        var folder = Path.Combine(plane, ".github", "workflows");
        if (!Directory.Exists(folder))
        {
            return 0;
        }
        var total = 0;
        foreach (var file in Directory.EnumerateFiles(folder).Where(f => Path.GetExtension(f) is ".yml" or ".yaml").Order(StringComparer.Ordinal))
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (IOException)
            {
                continue;
            }
            if (CiTriggers.Read(text).Any(t => (pushes && t.Event == "push" && CiTriggers.Passes(t, branch)) || (prOpening && t.Event == "pull_request" && CiTriggers.Passes(t, baseBranch ?? branch))))
            {
                total += CiCovers.JobsOf(plane, Path.GetFileName(file));
            }
        }
        return total;
    }

    /// <summary>
    /// Takes the reservation for a push of <paramref name="head"/> or throws <see cref="WaitsForCiException"/> with the words. A flight ahead in the order
    /// that still asks goes first. A count that could not be read holds the push, as full does. Nothing is asked of a fixed max-jobs.
    /// </summary>
    public async Task TakeAsync(string code, int rank, string repo, string branch, string head, int jobs, CancellationToken cancellationToken)
    {
        if (!Auto || jobs < 1)
        {
            _waiting.TryRemove(code, out _);
            return;
        }
        var now = time.GetUtcNow();
        var since = _waiting.TryGetValue(code, out var earlier) ? earlier.Since : now;
        var ahead = _waiting.Where(w => !w.Key.Equals(code, StringComparison.OrdinalIgnoreCase) && now - w.Value.Asked < Fresh
            && (w.Value.Rank, w.Value.Since).CompareTo((rank, since)) < 0).OrderBy(w => w.Value.Rank).ThenBy(w => w.Value.Since).Select(w => w.Key).FirstOrDefault();
        var verdict = ahead is null ? await keeper.ReserveAsync(repo, branch, head, jobs, cancellationToken) : null;
        if (verdict is { Fits: true })
        {
            _waiting.TryRemove(code, out _);
            return;
        }
        var why = verdict?.Words ?? $"{ahead} waits for CI ahead of it";
        if (now - since >= LongWait)
        {
            why = string.Create(CultureInfo.InvariantCulture, $"{why}; waiting since {since.UtcDateTime:yyyy-MM-dd HH:mm}Z");
        }
        _waiting[code] = new Waiter(rank, since, now, why);
        throw new WaitsForCiException(why);
    }

    /// <summary>The flight's push went or the flight is gone: it waits no more.</summary>
    public void Done(string code) => _waiting.TryRemove(code, out _);
}
