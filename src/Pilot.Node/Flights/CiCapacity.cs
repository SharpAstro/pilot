using System.Globalization;

namespace Pilot.Node.Flights;

/// <summary>
/// How much of GitHub's CI has room for flights, counted in jobs (PIL987): a pure judgement of numbers, as <see cref="JobFit"/> is, with no
/// clock, state or process in it. <see cref="CiCountReader"/> reads the numbers and <see cref="CiReservations"/> keeps what is promised;
/// every line that speaks of the count says it through here.
/// </summary>
public static class CiCapacity
{
    /// <summary>
    /// The jobs GitHub runs at once for an owner on the free plan (SharpAstro): 20, shared by every PR, every push to main and the merge queue,
    /// whichever node or person started them. A job past it waits in GitHub's queue, which is what the node keeps flights from piling on.
    /// </summary>
    public const int GitHubJobs = 20;

    /// <summary>The share of <see cref="GitHubJobs"/> flights may use unless <c>ci-flight-jobs</c> says otherwise: what is left (4) stays for the merge queue and main.</summary>
    public const int DefaultFlightShare = 16;

    /// <summary>How old a count may be and still be believed; an older one answers <see cref="Unreadable"/>, never a guess.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    /// <summary>How long a reservation holds its jobs when its run never shows in the count.</summary>
    public static readonly TimeSpan ReservationFor = TimeSpan.FromMinutes(5);

    /// <summary>What the node says when the count cannot be had: refused by GitHub, or older than <see cref="MaxAge"/>.</summary>
    public const string Unreadable = "the CI count could not be read";

    /// <summary>Whose a live run is: the merge queue's and main's, a flight's, or another's (a person's PR, a schedule), which counts only in the total.</summary>
    public enum Owner { QueueAndMain, Flight, Other }

    /// <summary>One live run's jobs yet to finish, and what says whose it is.</summary>
    /// <param name="Repo"><c>owner/name</c>.</param>
    /// <param name="Branch">The run's head branch (the queue's own branch for a merge_group run).</param>
    /// <param name="Head">The commit the run is for.</param>
    /// <param name="Jobs">The jobs it still has to finish, as <see cref="JobsToFinish"/> says.</param>
    public sealed record LiveRun(string Repo, long Id, string Branch, string Head, string Event, int Jobs, Owner Whose);

    /// <summary>The numbers of one read: the jobs of every live run, by whose they are.</summary>
    public sealed record Count(DateTimeOffset At, IReadOnlyList<LiveRun> Runs)
    {
        public int QueueAndMain => Of(Owner.QueueAndMain);

        public int Flights => Of(Owner.Flight);

        public int Other => Of(Owner.Other);

        public int Total => Runs.Sum(r => r.Jobs);

        private int Of(Owner whose) => Runs.Where(r => r.Whose == whose).Sum(r => r.Jobs);
    }

    /// <summary>The answer: it fits, or the words that say why not.</summary>
    public sealed record Verdict(bool Fits, string Words);

    /// <summary>
    /// Whose a run is. merge_group runs and pushes to the repo's default branch are the queue's and main's (flights never take their room);
    /// a run on a <c>flight/&lt;code&gt;</c> branch is a flight's; anything else counts only in the total.
    /// </summary>
    public static Owner Classify(string @event, string branch, string? defaultBranch) =>
        @event == "merge_group" || (@event == "push" && defaultBranch is { Length: > 0 } main && string.Equals(branch, main, StringComparison.Ordinal))
            ? Owner.QueueAndMain
            : branch.StartsWith("flight/", StringComparison.Ordinal) ? Owner.Flight : Owner.Other;

    /// <summary>
    /// The jobs a live run still has to finish. GitHub lists a job only once the jobs it needs are done, so a run's live jobs are fewer than
    /// what it will run: when a past completed run of the same workflow and event is known, that run's not-skipped jobs less those this one has
    /// done stand for it, if more. Jobs on a self-hosted runner are counted in neither (they take no hosted slot).
    /// </summary>
    /// <param name="liveJobs">Jobs queued, waiting or in progress now, self-hosted ones left out.</param>
    /// <param name="doneJobs">Jobs of this run that completed, self-hosted ones left out.</param>
    /// <param name="pastNotSkipped">The not-skipped hosted jobs of a past completed run of the same workflow and event; null when none is known.</param>
    public static int JobsToFinish(int liveJobs, int doneJobs, int? pastNotSkipped) =>
        pastNotSkipped is { } past ? Math.Max(liveJobs, past - doneJobs) : liveJobs;

    /// <summary>
    /// What is free for flights: the smaller of the share less the flights' jobs and <see cref="GitHubJobs"/> less every job, less what is reserved
    /// (never below 0). 5 queue jobs beside 12 flight jobs under a share of 16 leave 3, and never the queue's room.
    /// </summary>
    public static int Free(Count count, int share, int reserved) =>
        Math.Max(0, Math.Min(share - count.Flights, GitHubJobs - count.Total) - reserved);

    /// <summary>The count's age is past <see cref="MaxAge"/> (or it is from the future): it is not believed.</summary>
    public static bool Stale(Count count, DateTimeOffset now) => now - count.At > MaxAge || count.At > now;

    /// <summary>
    /// Whether a run needing <paramref name="need"/> jobs may start. A run needing more than the share is let through only with no other flight job
    /// live (and none reserved), or it would never run; every other run needs its jobs free. A missing or stale count is no.
    /// </summary>
    public static Verdict Judge(int need, Count? count, DateTimeOffset now, int share, int reserved)
    {
        if (count is null || Stale(count, now))
        {
            return new Verdict(false, Unreadable);
        }
        var free = Free(count, share, reserved);
        var fits = need > share ? count.Flights == 0 && reserved == 0 : need <= free;
        return new Verdict(fits, fits ? Has(free, share) : free == 0 ? FullOf(count, share, reserved) : $"{Has(free, share)}, the run needs {Jobs(need)}");
    }

    /// <summary>The words for room: <c>CI has 9 of 16 free</c>.</summary>
    public static string Has(int free, int share) => string.Create(CultureInfo.InvariantCulture, $"CI has {free} of {share} free");

    /// <summary>The words for none: <c>CI full (16 of 16 in use)</c>.</summary>
    public static string Full(int inUse, int share) => string.Create(CultureInfo.InvariantCulture, $"CI full ({inUse} of {share} in use)");

    /// <summary>
    /// The words for no room, naming the bound that is full: the flights' share (<c>CI full (16 of 16 in use)</c>) when the flights' jobs and the
    /// reserved fill it, else GitHub's own (<c>CI full (20 of 20 jobs in use, 6 of them flights')</c>), as when the queue, main and others fill it with
    /// the flights well inside their share.
    /// </summary>
    public static string FullOf(Count count, int share, int reserved)
    {
        var flights = count.Flights + reserved;
        return flights >= share
            ? Full(share, share)
            : string.Create(CultureInfo.InvariantCulture, $"CI full ({GitHubJobs} of {GitHubJobs} jobs in use, {flights} of them flights')");
    }

    /// <summary>The line of a count for <c>pilot status</c>: the room in the same words, the three kinds of jobs and the count's age.</summary>
    public static string Line(Count count, DateTimeOffset now, int share, int reserved)
    {
        var free = Free(count, share, reserved);
        var age = now - count.At;
        var words = free == 0 ? FullOf(count, share, reserved) : Has(free, share);
        return Stale(count, now)
            ? $"{Unreadable} (last read {Age(age)} ago: {words})"
            : string.Create(CultureInfo.InvariantCulture, $"{words}: {count.Flights} flight, {count.QueueAndMain} queue and main, {count.Other} other jobs of {GitHubJobs}{(reserved > 0 ? $", {reserved} reserved" : "")}, read {Age(age)} ago");
    }

    private static string Jobs(int n) => n == 1 ? "1 job" : string.Create(CultureInfo.InvariantCulture, $"{n} jobs");

    private static string Age(TimeSpan age) => age.TotalSeconds < 90
        ? string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, (int)age.TotalSeconds)} s")
        : string.Create(CultureInfo.InvariantCulture, $"{(int)age.TotalMinutes} min");
}
