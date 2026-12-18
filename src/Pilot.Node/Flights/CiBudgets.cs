using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// PIL795: what a flight's PR has spent of GitHub Actions, and when that is too much. The node counts it from the Actions API
/// (<see cref="IGitHub.CiRunsAsync"/>): runner-minutes (the sum of every job of every run on the branch), runs, failed and cancelled
/// runs, and how long the CI has been red. PIL987: the node stops pushing for a flight when its CI makes no progress (the last
/// <c>flight-ci-red-runs</c> finished runs of a workflow red with the same failures), has been red for more than
/// <see cref="NodeSettings.FlightCiRedHours"/> hours, or runs from a workflow the flight's own push made trigger; runner-hours are shown and stop nothing.
/// </summary>
public static class CiBudgets
{
    /// <summary>The ring of a flight whose CI stopped (no progress, red too long, a self-made trigger): the numbers, and continue, land what is green, or split.</summary>
    public const string CapKind = CardKinds.CiCap;

    /// <summary>PIL1023: what a dismissed CI stop card says, and what the card itself says before anyone presses dismiss.</summary>
    public static string DismissedStays(string code) =>
        $"{code}'s CI stop stays; pushes stay stopped until you answer {Answers(code)}";

    /// <summary>The sentence on the cap card that says dismissing it does not lift the stop.</summary>
    public static string DismissKeepsStop(string code) =>
        $"Dismissing this card does not lift the stop: pushes stay stopped until you answer {Answers(code)}";

    private static string Answers(string code) => $"'mcp__pilot__flight_ci-budget {code} {Verbs.CiContinue}' (or {Verbs.CiLandGreen}, {Verbs.CiSplit}).";

    /// <summary>The Handled line a non-<c>continue</c> answer leaves, so the controller finds it.</summary>
    public const string AnsweredKind = "ci-cap-answered";

    /// <summary>How long a flight's CI may stay red, in a row, before the node stops pushing for it.</summary>
    public static TimeSpan RedBound { get; } = TimeSpan.FromHours(NodeSettings.FlightCiRedHours);

    /// <summary>Whether a run failed (failure, timed out, failed to start): what <see cref="FlightCi.Failed"/> counts and what makes a workflow red.</summary>
    public static bool Failed(CiRun run) => run.Conclusion is "failure" or "timed_out" or "startup_failure";

    /// <summary>
    /// The flight's CI as these runs say it, over <paramref name="before"/> (which keeps what the node decided: the extra budgets, the
    /// stop and the answer). Cancelled runs count as spend, never as red or green. PIL1283: a run in <paramref name="noModel"/> (an
    /// outside review that never reached a model) counts as spend and as a run, but neither as failed nor toward the red streak.
    /// </summary>
    public static FlightCi Count(IReadOnlyList<CiRun> runs, FlightCi? before, DateTimeOffset now, IReadOnlySet<long>? noModel = null) =>
        (before ?? new FlightCi()) with
        {
            RunnerMinutes = runs.Sum(r => r.RunnerMinutes),
            Runs = runs.Count,
            Failed = runs.Count(r => Failed(r) && noModel?.Contains(r.Id) != true),
            Cancelled = runs.Count(r => r.Conclusion == "cancelled"),
            RedSince = RedSince(runs, noModel),
            CountedAt = now,
        };

    /// <summary>
    /// When the CI went red, if it is red: some workflow's latest finished run (cancelled ones aside) failed, and it has not been green
    /// since; the time its first failure of that unbroken streak finished, the earliest of the red workflows. Null when none is red.
    /// </summary>
    public static DateTimeOffset? RedSince(IReadOnlyList<CiRun> runs, IReadOnlySet<long>? noModel = null)
    {
        DateTimeOffset? since = null;
        foreach (var workflow in runs.Where(r => noModel?.Contains(r.Id) != true).GroupBy(r => r.Name))
        {
            if (RedStreak(workflow) is not [.., { CompletedAt: { } start }])
            {
                continue;
            }
            since = since is { } earlier && earlier < start ? earlier : start;
        }
        return since;
    }

    /// <summary>
    /// The red streak of one workflow's <paramref name="runs"/>, newest first: its finished runs (cancelled and skipped ones aside) from the
    /// latest back to the last that did not fail, when the latest failed; empty when it is not red. <see cref="RedSince"/> counts from its last.
    /// </summary>
    public static List<CiRun> RedStreak(IEnumerable<CiRun> runs) =>
        [.. runs.Where(r => r.CompletedAt is not null && r.Conclusion is not (null or "cancelled" or "skipped")).OrderByDescending(r => r.CompletedAt).TakeWhile(Failed)];

    /// <summary>The kind of the node's own card about a flight's CI going red (PrChecks). It is about the CI, not a wait on a person, so it never holds the red clock.</summary>
    public const string ChecksFailedKind = "pr-checks-failed";

    /// <summary>
    /// PIL1023: whether the flight waits on a person, from its cards. A card in For you or Ring about the flight or one of its legs is a
    /// wait while open, except the cap card itself and the CI's own card (<see cref="ChecksFailedKind"/>), which the node raises about the
    /// CI and which would otherwise hold the clock that raises them. Handled-bin cards are the node's record, never a wait.
    /// </summary>
    public static PersonWait WaitOnPerson(IEnumerable<CardRow> cards, string code, DateTimeOffset? since)
    {
        var flight = Verbs.FlightTarget(code);
        var open = false;
        DateTimeOffset? ended = null;
        foreach (var card in cards)
        {
            if (card.Bin is not (CardBin.ForYou or CardBin.Ring) || card.Kind is CapKind or AnsweredKind or ChecksFailedKind
                || !(card.Subject == flight || card.Subject.StartsWith(flight + "/", StringComparison.Ordinal)))
            {
                continue;
            }
            if (card.State == CardState.Open)
            {
                open = true;
            }
            else if (card.ClosedAt is { } closed && (since is null || closed > since) && (ended is null || closed > ended))
            {
                ended = closed;
            }
        }
        return new PersonWait(open, ended);
    }

    /// <summary>
    /// PIL1321: whether the flight waits for admission now (its repo held by another flight, or the Opus cap: <see cref="FlightPhases.QueuedWhy"/>
    /// non-null, no leg flying), and when its last such wait ended (<see cref="FlightRow.AdmittedAt"/>, when after <paramref name="since"/>).
    /// A flight that could not fly cannot fix its CI, so the red clock counts again from its admission, as after a person wait.
    /// </summary>
    public static PersonWait WaitInQueue(FlightRow flight, IEnumerable<LegRow> legs, DateTimeOffset? since)
    {
        var open = FlightPhases.QueuedWhy(flight, legs) is not null;
        DateTimeOffset? ended = flight.AdmittedAt is { } admitted && (since is null || admitted > since) ? admitted : null;
        return new PersonWait(open, ended);
    }

    /// <summary>Both waits as one: waiting while either is open, and the later of the two ends.</summary>
    public static PersonWait Combine(PersonWait a, PersonWait b) =>
        new(a.Waiting || b.Waiting, a.LastEnded is { } x && (b.LastEnded is not { } y || x > y) ? a.LastEnded : b.LastEnded);

    /// <summary>Whether a flight waits on a person now, and when the latest such wait ended (null if none did).</summary>
    public readonly record struct PersonWait(bool Waiting, DateTimeOffset? LastEnded);

    /// <summary>
    /// PIL987: the finished red runs of one workflow that count toward the no-progress stop, newest first: its <see cref="RedStreak"/>, with the
    /// no-model runs of <paramref name="noModel"/> left out and the runs that finished before <paramref name="since"/> (the owner's last
    /// <c>continue</c>) left out, so the streak counts afresh from then.
    /// </summary>
    public static List<CiRun> CountedRedRuns(IEnumerable<CiRun> workflowRuns, IReadOnlySet<long>? noModel, DateTimeOffset? since) =>
        [.. RedStreak(workflowRuns.Where(r => noModel?.Contains(r.Id) != true)).Where(r => since is not { } ack || r.CompletedAt > ack)];

    /// <summary>What one workflow's runs did not fix: the newest <see cref="NoProgressStop.Runs"/> runs, and the failures every one of them still has.</summary>
    public sealed record NoProgressStop(string Workflow, IReadOnlyList<CiRun> Runs, IReadOnlyList<string> Failures);

    /// <summary>
    /// PIL987: the no-progress rule, pure. Over <paramref name="redRuns"/> (one workflow's <see cref="CountedRedRuns"/>, newest first) the newest
    /// <paramref name="n"/> runs whose failures are known (<paramref name="failures"/> by run id: failing test names, else compiler errors, else
    /// failed job names; a run with none listed or an empty set has no known failures and does not count toward the N) stop the flight when
    /// every failure of the oldest of them is still in each later one. Failures that differ because an earlier one was fixed do not stop it.
    /// </summary>
    public static NoProgressStop? NoProgress(IReadOnlyList<CiRun> redRuns, int n, IReadOnlyDictionary<long, IReadOnlySet<string>> failures)
    {
        var known = redRuns.Where(r => failures.TryGetValue(r.Id, out var set) && set.Count > 0).Take(n).ToList();
        if (known.Count < n || n < 2)
        {
            return null;
        }
        var oldest = failures[known[^1].Id];
        return known.All(r => oldest.IsSubsetOf(failures[r.Id])) ? new NoProgressStop(known[0].Name, known, [.. oldest.Order(StringComparer.Ordinal)]) : null;
    }

    /// <summary>The words of a no-progress stop: <c>3 runs of CI in a row (#12, #13, #14) failed with the same 2 tests: A, B</c>.</summary>
    public static string NoProgressWhy(NoProgressStop stop)
    {
        var shown = stop.Failures.Take(5).Select(f => f.Length <= 120 ? f : f[..117] + "...");
        var more = stop.Failures.Count > 5 ? $" and {stop.Failures.Count - 5} more" : "";
        return $"its last {stop.Runs.Count} runs of {stop.Workflow} in a row (run {string.Join(", ", stop.Runs.Reverse().Select(r => r.Id))}) all failed with {(stop.Failures.Count == 1 ? "the same failure" : $"the same {stop.Failures.Count} failures")}, none fixed: {string.Join("; ", shown)}{more}";
    }

    /// <summary>
    /// PIL987: the self-made trigger stop, pure. A run on the flight's branch from a workflow file that triggers on <c>pull_request</c> or <c>push</c> for
    /// that branch at the flight's head, while the same file at its base is absent or has no such trigger, is a run the flight made happen by its
    /// own pushes: it stops. <paramref name="head"/> and <paramref name="baseText"/> are the file's text (null when absent).
    /// </summary>
    public static bool TriggersOnItsOwnPush(string branch, string baseBranch, string? head, string? baseText) =>
        head is not null && CiTriggers.TriggersOn(head, branch, baseBranch) && !(baseText is not null && CiTriggers.TriggersOn(baseText, branch, baseBranch));

    /// <summary>
    /// Why the flight's pushes should stop, in numbers, or null: its CI red for more than <see cref="RedBound"/>. The red
    /// clock counts from the latest of when it went red, when the owner last said continue, and when the flight's last wait on a person
    /// ended (<paramref name="wait"/>, PIL1023; a wait for admission in the queue counts too, PIL1321); while a wait is open it does not run, so no red reason.
    /// PIL987: runner-hours stop nothing; the no-progress and self-made-trigger stops are judged by the caller, which reads the runs' logs and files.
    /// </summary>
    public static string? Why(FlightCi ci, DateTimeOffset now, PersonWait wait = default)
    {
        if (ci.RedSince is { } red && !wait.Waiting)
        {
            var since = red;
            if (ci.RedAcknowledgedAt is { } acknowledged && acknowledged > since)
            {
                since = acknowledged;
            }
            if (wait.LastEnded is { } ended && ended > since)
            {
                since = ended;
            }
            if (now - since > RedBound)
            {
                return $"its PR's CI has been red for {Hours((now - since).TotalHours)} hours, past the bound of {NodeSettings.FlightCiRedHours} ({Numbers(ci)})";
            }
        }
        return null;
    }

    /// <summary>The CI in one line: <c>31 runs, 9 failed, 2 cancelled, 4.3 runner-hours</c>. The runner-hours are information: they stop nothing.</summary>
    public static string Numbers(FlightCi ci) =>
        $"{ci.Runs} {(ci.Runs == 1 ? "run" : "runs")}, {ci.Failed} failed, {ci.Cancelled} cancelled, {Hours(ci.RunnerHours)} runner-hours"
        + (ci.RedSince is { } red ? $", red since {red.ToLocalTime():HH:mm}" : "");

    private static string Hours(double hours) => hours.ToString("0.0", CultureInfo.InvariantCulture);
}
