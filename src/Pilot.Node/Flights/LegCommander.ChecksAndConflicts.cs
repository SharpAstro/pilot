using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// A PR whose checks failed or that conflicts with its base: the cards and the legs that answer them.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>
    /// A reviewed PR whose checks failed: taken as a review asking for changes, so its PR goes back to draft, its merge card
    /// closes, and the ring offers the go-around a done leg otherwise refuses. PIL53's review passed while the Linux runner
    /// failed two of its tests, and no verb could send it round (2026-10-23). Null when done; else why not.
    /// </summary>
    public async Task<string?> ChecksFailedAsync(string code, string head, CancellationToken cancellationToken)
    {
        // A review still reading the head is left to its reviewer: its pass is refused on red CI (#1351), and no round goes beside it.
        if (state.Flights().FirstOrDefault(f => f.Code == code) is { Review.State: ReviewState.Reviewing })
        {
            return null;
        }
        // A round or a review being started sends nothing (the same answer SendBackAsync gives under the lock): said before the failed run's log is read.
        if (RoundBeingStarted(code))
        {
            return ChecksNotSent;
        }
        // One read of the failed run serves the tests and the compiler errors.
        var (failed, errors) = await FailedRunLinesAsync(code, cancellationToken);
        // Read with the flight entered, inside the send-back: a changes review whose findings round was never sent keeps its findings in this round's brief.
        var refused = await SendBackAsync(code, number => (UnsentFindings(code) is { } unsent ? $"the review's findings, not yet fixed: {unsent}\n\n" : "") + ChecksFailedWhy(head, number, failed, errors), "its checks failed", cancellationToken, SendBackReason.ChecksFailed, headThatFailed: head);
        // Kept for the fix round's finish, whose rerun takes them into the leg's check: the leg does not finish while one of them fails.
        if (refused is null && failed.Count > 0)
        {
            state.UpdateFlight(code, f => f with { FailedTests = [.. failed] });
        }
        return refused;
    }

    /// <summary>
    /// The answer of <see cref="ChecksFailedAsync"/> when a round or a review of the flight is being started, or a leg is no longer done: nothing
    /// was sent and nothing raised, so the head is not kept as tried and the next look asks again (pilot #1897, the TIA2778 race).
    /// </summary>
    internal const string ChecksNotSent = "a round or a review of the flight is being started, so no round was sent";

    /// <summary>The answer of <see cref="ChecksFailedAsync"/> when origin's branch holds another head than the one that failed: nothing was sent, the next look judges the new head (pilot #2155).</summary>
    internal const string ChecksHeadReplaced = "the branch has moved past the head whose checks failed, so nothing was sent";

    /// <summary>Whether a round or a review of the flight is being started, or a leg of it is no longer done: no failed-checks round goes now.</summary>
    internal bool RoundBeingStarted(string code) =>
        Starting(code) || state.Legs(code) is not { Length: > 0 } flown || flown.Any(l => l.State != LegState.Done);

    /// <summary>Whether <paramref name="why"/> is <see cref="ChecksNotSent"/> or <see cref="ChecksHeadReplaced"/>.</summary>
    internal static bool IsNotSent(string? why) => why is ChecksNotSent or ChecksHeadReplaced;

    /// <summary>How a failed-checks report starts (<see cref="ChecksFailedWhy"/> and the card's go-around brief): what tells it from a review's findings.</summary>
    private const string ChecksFailedOpening = "the PR's checks failed";

    /// <summary>
    /// The short sha of the head whose checks failed, read from a review's <paramref name="report"/> that opens with
    /// <see cref="ChecksFailedWhy"/>'s words; null for any other report: one that opens with unfixed findings, or a person's go-around
    /// that names the check first. The report is read, not a stored field, since rows already stored have only it (pilot #2155).
    /// </summary>
    internal static string? FailedHeadOf(string? report)
    {
        const string opening = ChecksFailedOpening + " on ";
        if (report is null || !report.StartsWith(opening, StringComparison.Ordinal))
        {
            return null;
        }
        var end = report.IndexOf(':', opening.Length);
        return end > opening.Length ? report[opening.Length..end] : null;
    }

    // The findings of a changes review that no leg answered (none finished at or after the verdict, the rule of PrMarks.AnsweredSince), else null.
    private string? UnsentFindings(string code) =>
        state.Flights().FirstOrDefault(f => f.Code == code) is { Review: { State: ReviewState.Changes, Report: { Length: > 0 } report } review }
            && !report.StartsWith(ChecksFailedOpening, StringComparison.Ordinal)
            && !state.Legs(code).Any(l => l.State == LegState.Done && PrMarks.AnsweredSince(l, review))
            ? report : null;

    /// <summary>
    /// What a fix round for failed checks is told: where to read them, and, when the failed run's log names them, the tests by name with
    /// the word to run each before finishing (pilot #1168: PIL1160's fix round changed comments and left the one failing test, which no
    /// brief named, and its next run failed on it again), and its compiler errors (PIL270).
    /// </summary>
    internal static string ChecksFailedWhy(string head, int number, IReadOnlyList<string> failed, IReadOnlyList<string>? errors = null) =>
        $"{ChecksFailedOpening} on {CommitRefs.Short(head)}: read them (gh pr checks {number}, then gh run view <run> --log-failed; when gh pr checks meets GitHub's rate limit, over REST: gh api repos/{{owner}}/{{repo}}/commits/<head>/check-runs for each run's name, conclusion and html_url, then gh api repos/{{owner}}/{{repo}}/actions/jobs/<id>/logs for a failed job's log), make them pass on every runner, and push"
        + (failed.Count == 0 ? "" : $". The failed run names these tests: {string.Join(", ", failed.Take(MostFailedNamed))}{(failed.Count > MostFailedNamed ? $" and {failed.Count - MostFailedNamed} more" : "")}. Run each of them in your check before you finish: a fix that leaves one failing comes back as the same failure")
        + (errors is not { Count: > 0 } ? "" : $". The failed run's log has these compiler errors: {string.Join("; ", errors.Take(MostFailedNamed))}{(errors.Count > MostFailedNamed ? $" and {errors.Count - MostFailedNamed} more" : "")}");

    // The most failed tests (and compiler errors) a fix round's brief names; the rest are counted.
    private const int MostFailedNamed = 8;

    // The tests and the compiler errors the PR's failed run names, from its log, read once; none when it cannot be read (the brief then says only where to read them).
    private async Task<(IReadOnlyList<string> Tests, IReadOnlyList<string> Errors)> FailedRunLinesAsync(string code, CancellationToken cancellationToken)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == code) is not { PullRequest: { } number } flight)
        {
            return ([], []);
        }
        try
        {
            return await github.FailedRunAsync(flight.RepoPath, number, mergeGroup: false, cancellationToken) is { } run
                ? ([.. FailureSignature.Tests(run.Log).Select(t => FailureSignature.NameOf(t.Test)).Distinct(StringComparer.Ordinal)],
                    [.. TestFailures.CompilerErrors(run.Log.Split('\n'))])
                : ([], []);
        }
        catch (Exception ex) when (ex is FlightException or IOException or System.Text.Json.JsonException)
        {
            return ([], []);
        }
    }

    /// <summary>One line of a reason, cut at 80 characters: what a card title carries of a longer detail.</summary>
    public static string OneLine(string text)
    {
        var line = text.Split('\n')[0].Trim().TrimEnd('.', ':', ';');
        return line.Length > 80 ? line[..77].TrimEnd() + "..." : line;
    }

    /// <summary>The title of the card for a PR whose failed checks the node could not send back: the reason is in it.</summary>
    public static string ChecksFailedTitle(string code, int number, string? failedName, string why) =>
        $"{code}'s PR #{number} fails {(failedName is { Length: > 0 } ? $"check {failedName}" : "its checks")} and the leg could not be sent back: {OneLine(why)}";

    /// <summary>What the node tried for a PR whose failed checks it could not send back, and what each choice does.</summary>
    public string ChecksFailedSummary(string code, int number, string why, IReadOnlyList<CardChoice> choices) =>
        $"The PR #{number} of {code} fails its checks; the node tried to send the last leg back and could not ({OneLine(why)})." +
        (choices.Count > 0 ? " A fresh worker, told what failed, can fix them." : " Fix them by hand, then dismiss this.");

    /// <summary>The choice that sends the flight's last leg round on a PR's failed checks, as the card's one action.</summary>
    public IReadOnlyList<CardChoice> ChecksFailedChoices(string code, string head, int number) =>
        state.Legs(code).OrderBy(l => l.Order).LastOrDefault() is { } last
            ? [new CardChoice { Label = Verbs.FreshWorker, Verb = Verbs.GoAround, Target = Verbs.LegTarget(code, last.Name),
                Args = [$"{ChecksFailedOpening} on {CommitRefs.Short(head)}: read them (gh pr checks {number}, then gh run view <run> --log-failed; when gh pr checks meets GitHub's rate limit, over REST: gh api repos/{{owner}}/{{repo}}/commits/<head>/check-runs for each run's name, conclusion and html_url, then gh api repos/{{owner}}/{{repo}}/actions/jobs/<id>/logs for a failed job's log), make them pass on every runner, and push"] }]
            : [];

    /// <summary>Says text to a session row (a node say), true when it was delivered; null where there is none (a test that tells no one).</summary>
    public Func<string, string, CancellationToken, Task<bool>>? Say { get; set; }

    /// <summary>
    /// A flight's PR that conflicts with its base is the node's own work, said to no one: no card of any kind. This is the one entry point of
    /// every path that finds the conflict (the PR sweeps, a queue drop, the merge card, a PR recheck, the merge command, a PR open). A leg
    /// flying on the plane with a live worker is told to merge the base, with the conflict brief, and nothing else starts; otherwise the last
    /// leg, when it is done, goes round by the node with the brief. Once for each head of the base. Null when a worker is resolving it (told now,
    /// or already for this head); else why none could be. <paramref name="lockHeld"/> is true for a caller that holds the leg lock already (the
    /// merge command, a PR open).
    /// </summary>
    public async Task<string?> ResolveConflictAsync(string code, string why, CancellationToken cancellationToken, bool lockHeld = false)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == code) is not { } flight)
        {
            return $"{code} is not a flight";
        }
        if (OnHoldRefusal(flight) is { } onHold)
        {
            return onHold;
        }
        if (flight.State != FlightState.Flying || !Directory.Exists(flight.Worktree))
        {
            return $"{code} is not a flying flight with a plane";
        }
        // The plane's view of the base is as old as its last fetch: GitHub has the conflict against the base as it is now, so the brief
        // and the once-per-head key must be made from the base as it is now. A failed fetch leaves the view as it was.
        await git.RunAsync(["fetch", "--quiet", "origin"], flight.Worktree, cancellationToken);
        var head = await git.RunAsync(["rev-parse", flight.Base], flight.Worktree, cancellationToken);
        var key = head.Ok ? head.Output.Trim() : "";
        if (key.Length == 0)
        {
            return "the base head could not be read";
        }
        if (_conflictSent.TryGetValue(code, out var sent) && sent == key)
        {
            // Told or sent round for this head already: its worker is on it, or stopped, and the stop has its own leg-failed card.
            return null;
        }
        var legs = state.Legs(code).OrderBy(l => l.Order).ToArray();
        var detail = await ConflictDetailAsync(flight, cancellationToken);
        var brief = ConflictBrief(why, detail);
        // A leg flying on the plane is the one to merge the base: a second worker on the same plane would only clash with it.
        var flying = legs.FirstOrDefault(l => l.State == LegState.Flying && l.WorkerJob is { } job
            && state.Sessions().Any(s => s.Id == job && s.State is not (SessionState.Ended or SessionState.Failed)));
        if (flying?.WorkerJob is { } live)
        {
            if (Say is null)
            {
                return $"{code}/{flying.Name}'s worker cannot be told: this node has no way to say a line";
            }
            try
            {
                if (!await Say(live, $"[the node] {brief}. Merge the base into your plane now, then go on with your leg.", cancellationToken))
                {
                    return $"{code}/{flying.Name}'s worker could not be told";
                }
            }
            catch (Exception ex) when (ex is FlightException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return $"{code}/{flying.Name}'s worker could not be told ({ex.Message})";
            }
            // A worker told to merge the base is no rung of the ladder: if it stops, the leg-failed card says so.
            _conflictLadder.TryRemove(code, out _);
            _conflictSent[code] = key;
            return null;
        }
        if (legs.LastOrDefault() is not { State: LegState.Done } last)
        {
            return legs.LastOrDefault() is { } notDone ? $"the last leg, {notDone.Name}, is {notDone.State.ToString().ToLowerInvariant()}" : "the flight has no leg";
        }
        // A fresh head of the base starts the ladder over at its first rung: sonnet.
        var sentRound = await SendConflictRoundAsync(flight, last, why, detail, rung: 1, key, lastReport: null, lockHeld, cancellationToken);
        if (sentRound is not null)
        {
            return sentRound;
        }
        _conflictSent[code] = key;
        return null;
    }

    /// <summary>
    /// Sends <paramref name="leg"/> round as the conflict worker of <paramref name="rung"/> (<see cref="RoleModels.ConflictWorkerFor"/>): the
    /// go-around is passed the rung's model and effort and its label and reason name the rung, and the flight's ladder is kept so the leg's
    /// end can start the next rung. Null when the round started; else why not.
    /// </summary>
    private async Task<string?> SendConflictRoundAsync(FlightRow flight, LegRow leg, string why, string detail, int rung, string baseHead, string? lastReport, bool lockHeld, CancellationToken cancellationToken)
    {
        var (model, effort, words) = Models.ConflictWorkerFor(rung);
        var round = new ConflictRung(rung, model, effort, words);
        var brief = ConflictBrief(why, detail, round, lastReport);
        var command = new CommandRequest { Verb = Verbs.GoAround, Target = Verbs.LegTarget(flight.Code, leg.Name), Args = [brief], Who = LegWatch.Who };
        // The round the leg is on once the go-around has started: the ladder only reads a leg's end as its own while the leg is still there.
        var ladder = new ConflictLadder(baseHead, rung, leg.Name, leg.GoArounds + 1);
        if (lockHeld)
        {
            try
            {
                await GoAroundAsync(command, cancellationToken, conflictRound: true, rung: round);
            }
            catch (FlightException ex)
            {
                return ex.Message;
            }
        }
        else
        {
            // Through the command route, which takes the lock and waits for the launch; the go-around finds its why among these and is no review's round.
            _conflictRounds[flight.Code] = new ConflictRound(brief.Trim(), round);
            var result = await RunAsync(command, cancellationToken);
            if (!result.Ok)
            {
                return result.Error ?? "the go-around was refused";
            }
        }
        _conflictLadder[flight.Code] = ladder;
        return null;
    }

    /// <summary>The rung of the conflict ladder a go-around starts its worker on: its model and effort, and the words that name it.</summary>
    private sealed record ConflictRung(int Number, string Model, string? Effort, string Words)
    {
        public string Name => $"conflict worker {Number} of {RoleModels.ConflictRungs} ({Words})";
    }

    /// <summary>A conflict round asked for through the command route: its brief, which the go-around finds again, and its rung.</summary>
    private sealed record ConflictRound(string Brief, ConflictRung Rung);

    /// <summary>Where a flight's conflict stands on the ladder: the base head it is for, the rung last sent, the leg flying it and that leg's go-around count then.</summary>
    private sealed record ConflictLadder(string BaseHead, int Rung, string Leg, int Round);

    /// <summary>The flights whose conflict is on the ladder (PIL846), by flight. Not kept over a node restart: a conflict worker that fails after one is the leg-failed card's.</summary>
    private readonly ConcurrentDictionary<string, ConflictLadder> _conflictLadder = new(StringComparer.Ordinal);

    /// <summary>The card kind of a conflict whose last rung found the two sides change the same behaviour in opposite ways: the person's to choose.</summary>
    public const string ConflictDecisionKind = "conflict-decision";

    /// <summary>
    /// A leg that was flying a conflict round ended without resolving it: failed, or done with the plane's test merge of the base still
    /// conflicting at the same base head. The next rung starts at once, told what the last worker said; a new base head starts the ladder over
    /// at rung 1. Past the last rung, a report in the <see cref="ConflictDecision"/> shape rings one decision card; any other report is left
    /// to the caller (the leg-failed card). True when the node dealt with it (a rung sent or the card raised); false when the leg is not on the
    /// ladder, or nothing could be sent. The leg is recorded failed while the round starts, and as it was when none could.
    /// </summary>
    private async Task<bool> ConflictRoundEndedAsync(FlightRow flight, LegRow leg, string report, CancellationToken cancellationToken)
    {
        if (!_conflictLadder.TryGetValue(flight.Code, out var ladder) || ladder.Leg != leg.Name || ladder.Round != leg.GoArounds)
        {
            return false;
        }
        var head = await BaseHeadAsync(flight, cancellationToken);
        if (head.Length == 0)
        {
            _conflictLadder.TryRemove(flight.Code, out _);
            return false;
        }
        var rung = ladder.BaseHead == head ? ladder.Rung + 1 : 1;
        if (rung > RoleModels.ConflictRungs)
        {
            _conflictLadder.TryRemove(flight.Code, out _);
            if (ConflictDecision.TryParse(report) is not { } decision)
            {
                return false;
            }
            state.PutLeg(leg with { State = LegState.Failed, FinishedAt = time.GetUtcNow(), Report = report, Wait = null, HeldFinish = null, Recheck = null });
            RaiseConflictDecision(flight, leg, decision);
            return true;
        }
        var failed = leg with { State = LegState.Failed, FinishedAt = time.GetUtcNow(), Report = report.Length > 0 ? report : "failed", Wait = null, HeldFinish = null, Recheck = null };
        state.PutLeg(failed);
        var why = ladder.BaseHead == head
            ? $"the last conflict worker (rung {ladder.Rung}) did not resolve it"
            : "the base moved on";
        var notSent = await SendConflictRoundAsync(flight, failed, why, await ConflictDetailAsync(flight, cancellationToken), rung, head, report.Length > 0 ? report : null, lockHeld: true, cancellationToken);
        if (notSent is not null)
        {
            // Nothing could start (the go-around cap, a start refused): the leg is as its worker left it, for the leg-failed card.
            state.PutLeg(leg);
            _conflictLadder.TryRemove(flight.Code, out _);
            return false;
        }
        _conflictSent[flight.Code] = head;
        return true;
    }

    private async Task<string> BaseHeadAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        await git.RunAsync(["fetch", "--quiet", "origin"], flight.Worktree, cancellationToken);
        var head = await git.RunAsync(["rev-parse", flight.Base], flight.Worktree, cancellationToken);
        return head.Ok ? head.Output.Trim() : "";
    }

    /// <summary>
    /// Whether a conflict worker's leg that says it is done left the conflict as it was: the flight is on the ladder for this leg and round and
    /// a test merge of the base, as it is now, into the plane still conflicts. Whether that is the same base head or a new one is for
    /// <see cref="ConflictRoundEndedAsync"/> to say: the same head is the next rung, a new one starts the ladder over.
    /// </summary>
    private async Task<bool> ConflictStillAsync(FlightRow flight, LegRow leg, CancellationToken cancellationToken)
    {
        if (!_conflictLadder.TryGetValue(flight.Code, out var ladder) || ladder.Leg != leg.Name || ladder.Round != leg.GoArounds)
        {
            return false;
        }
        await BaseHeadAsync(flight, cancellationToken);
        var tree = await git.RunAsync(["merge-tree", "--write-tree", "--name-only", "--no-messages", "HEAD", flight.Base], flight.Worktree, cancellationToken);
        return tree.ExitCode == 1;
    }

    private void RaiseConflictDecision(FlightRow flight, LegRow leg, ConflictDecision decision)
    {
        var target = Verbs.LegTarget(flight.Code, leg.Name);
        var files = string.Join(", ", decision.Files);
        var fileWords = decision.Files.Length == 1 ? decision.Files[0] : $"{decision.Files[0]} and {decision.Files.Length - 1} more";
        var detail = $"The last of {RoleModels.ConflictRungs} conflict workers found that the PR and its base change the same behaviour in opposite ways, so both cannot stay.\n" +
            $"Files: {files}\nOn the base: {decision.OnBase}\nOn the branch: {decision.OnBranch}\n" +
            $"Keeping the base's behaviour costs: {decision.KeepBaseCosts}\nKeeping the branch's behaviour costs: {decision.KeepBranchCosts}";
        // What the next worker runs on is the detail's, never the button's (#797).
        if (Models.NextWorkerNote(leg) is { } nextWorker)
        {
            detail = $"{detail}\n{nextWorker}";
        }
        // The title says what happened, the first line what to choose and why; the buttons say only which side stays.
        state.RaiseCard(CardBin.Ring, ConflictDecisionKind, target,
            $"{flight.Code}'s PR and its base change {fileWords} in opposite ways",
            detail,
            [
                new CardChoice { Label = KeepBaseLabel, Verb = Verbs.GoAround, Target = target, Args = [ConflictKeepBrief("base", decision)] },
                new CardChoice { Label = KeepBranchLabel, Verb = Verbs.GoAround, Target = target, Args = [ConflictKeepBrief("branch", decision)] },
            ],
            summary: $"Choose the side whose behaviour stays in {Clip(files)}: {flight.Code}'s PR and its base change it in opposite ways, and the workers sent to merge them could not keep both. Keeping the base's costs: {Clip(decision.KeepBaseCosts)}. Keeping the branch's: {Clip(decision.KeepBranchCosts)}.");
    }

    /// <summary>The conflict-decision card's button that keeps the base's behaviour where the two sides disagree.</summary>
    public const string KeepBaseLabel = "Keep the base's behaviour";

    /// <summary>The conflict-decision card's button that keeps the branch's behaviour where the two sides disagree.</summary>
    public const string KeepBranchLabel = "Keep the branch's behaviour";

    /// <summary>What the leg round a decision card's choice sends is told: the conflict, which side wins, and what the other side's work loses.</summary>
    private static string ConflictKeepBrief(string side, ConflictDecision decision)
    {
        var keepBase = side == "base";
        return $"the PR conflicts with its base ({string.Join(", ", decision.Files)}); the person decided: keep the {side}'s behaviour. On the base: {decision.OnBase}. On the branch: {decision.OnBranch}. " +
            $"Keep the {side}'s behaviour in those files and drop the {(keepBase ? "branch" : "base")}'s where the two disagree; that costs: {(keepBase ? decision.KeepBaseCosts : decision.KeepBranchCosts)}. " +
            $"Keep every other change of both sides. Rule: {UpdateInstruction}";
    }

    /// <summary>What a Handled line or a refusal says once a conflict is a worker's: nothing rings.</summary>
    public const string WorkerResolves = "a worker is resolving it";

    /// <summary>
    /// The brief a worker is told when its flight's PR conflicts with its base: the conflict, what each side did in the files and the base's
    /// commits that touch them, and the rule. Keep both sides' work; on a version pin take the higher.
    /// </summary>
    public static string ConflictBrief(string why, string detail = "") =>
        $"the PR conflicts with its base ({why}).{(detail.Length > 0 ? $"\n{detail}\n" : " ")}Rule: {UpdateInstruction}. Keep both sides' work; on a version pin line (a PackageVersion in Directory.Packages.props, say) take the higher of the two versions";

    /// <summary>
    /// The brief of a conflict worker on a rung of the ladder (PIL846): <see cref="ConflictBrief(string, string)"/> with the rung named first,
    /// what the last worker reported, and how to report when the two sides cannot both stay (<see cref="ConflictDecision.Shape"/>).
    /// </summary>
    private static string ConflictBrief(string why, string detail, ConflictRung rung, string? lastReport) =>
        $"[{rung.Name}] {ConflictBrief(why, detail)}" +
        (lastReport is { Length: > 0 } ? $"\nThe worker before you stopped and reported:\n{lastReport}\n" : "\n") +
        "If you find that the two sides change the same behaviour in opposite ways, so that keeping both sides' work is impossible, do not guess and do not drop either side: " +
        $"abort the merge (git merge --abort) and finish the leg failed with a report in exactly this shape, one field a line:\n{ConflictDecision.Shape}";

    /// <summary>The most files of a conflict the brief lists one by one.</summary>
    private const int ConflictFilesShown = 12;

    /// <summary>The most commits of the base the brief names for one file.</summary>
    private const int ConflictCommitsShown = 8;

    /// <summary>
    /// What the plane says of the conflict: the files a test merge of the base conflicts in (<c>git merge-tree</c>, else the files both sides
    /// changed), the merge base, and for each file what each side added since it and the commits on the base that touch it. Empty when git
    /// cannot say.
    /// </summary>
    private async Task<string> ConflictDetailAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        var cwd = flight.Worktree;
        var baseRef = flight.Base;
        var found = await git.RunAsync(["merge-base", "HEAD", baseRef], cwd, cancellationToken);
        if (!found.Ok || found.Output.Trim() is not { Length: > 0 } mergeBase)
        {
            return "";
        }
        var files = new List<string>();
        var tree = await git.RunAsync(["merge-tree", "--write-tree", "--name-only", "--no-messages", "HEAD", baseRef], cwd, cancellationToken);
        if (tree.ExitCode == 1)
        {
            files.AddRange(Lines(tree.Output).Skip(1).Distinct(StringComparer.Ordinal));
        }
        if (files.Count == 0)
        {
            // An older git (no merge-tree --write-tree) or a merge that went clean here: the files both sides changed.
            var mine = await git.RunAsync(["diff", "--name-only", mergeBase, "HEAD"], cwd, cancellationToken);
            var theirs = await git.RunAsync(["diff", "--name-only", mergeBase, baseRef], cwd, cancellationToken);
            if (mine.Ok && theirs.Ok)
            {
                var onBase = Lines(theirs.Output).ToHashSet(StringComparer.Ordinal);
                files.AddRange(Lines(mine.Output).Where(onBase.Contains));
            }
        }
        if (files.Count == 0)
        {
            return "";
        }
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Merging {baseRef} (merge base {CommitRefs.Short(mergeBase)}) conflicts in {files.Count} file{(files.Count == 1 ? "" : "s")}:");
        foreach (var file in files.Take(ConflictFilesShown))
        {
            var ours = await SideAddedAsync(cwd, mergeBase, "HEAD", file, cancellationToken);
            var onTheBase = await SideAddedAsync(cwd, mergeBase, baseRef, file, cancellationToken);
            text.Append(CultureInfo.InvariantCulture, $"\n- {file}: this branch {ours}; the base {onTheBase}");
            var log = await git.RunAsync(["log", "--oneline", $"--max-count={ConflictCommitsShown}", $"{mergeBase}..{baseRef}", "--", file], cwd, cancellationToken);
            foreach (var line in log.Ok ? Lines(log.Output) : [])
            {
                text.Append(CultureInfo.InvariantCulture, $"\n    {line}");
            }
        }
        if (files.Count > ConflictFilesShown)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n- and {files.Count - ConflictFilesShown} more: git status lists them once the merge is started");
        }
        return text.ToString();
    }

    private static IEnumerable<string> Lines(string output) => output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    /// <summary>What one side did to a file since the merge base, as lines added and removed; "left it alone" when it did not touch it.</summary>
    private async Task<string> SideAddedAsync(string cwd, string mergeBase, string side, string file, CancellationToken cancellationToken)
    {
        var numstat = await git.RunAsync(["diff", "--numstat", mergeBase, side, "--", file], cwd, cancellationToken);
        if (!numstat.Ok || numstat.Output.Split('\n')[0].Split('\t') is not { Length: >= 3 } parts)
        {
            return "left it alone";
        }
        return parts[0] == "-" ? "changed it (binary)" : $"added {parts[0]} and removed {parts[1]} lines";
    }

    /// <summary>The base head each flight's conflict was last put to a worker for: one send a conflict, never a loop.</summary>
    private readonly ConcurrentDictionary<string, string> _conflictSent = new(StringComparer.Ordinal);

    /// <summary>The plane's and the base's heads (as one string) at the PR open that last conflicted, by flight: the sweep does not open it again until one moves.</summary>
    private readonly ConcurrentDictionary<string, string> _conflictOpenTried = new(StringComparer.Ordinal);

    private async Task<string> ConflictHeadsAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        var baseHead = await git.RunAsync(["rev-parse", flight.Base], flight.Worktree, cancellationToken);
        var planeHead = await git.RunAsync(["rev-parse", "HEAD"], flight.Worktree, cancellationToken);
        return $"{(baseHead.Ok ? baseHead.Output.Trim() : "")} {(planeHead.Ok ? planeHead.Output.Trim() : "")}";
    }

    /// <summary>The brief of a conflict round the node asked for through the command route, by flight: the go-around that carries it is no review's round.</summary>
    private readonly ConcurrentDictionary<string, ConflictRound> _conflictRounds = new(StringComparer.Ordinal);

    /// <summary>What to do to bring the plane up to date with its base: merge it in, never rebase, never force push.</summary>
    public const string UpdateInstruction = "fetch, then merge origin/<base> into the plane (git merge --no-edit, never a rebase), resolving every conflict so both sides' work stays, rerun the check, and push plain (never --force or --force-with-lease)";

    /// <summary>
    /// Sets on GitHub what an earlier refusal left: the review comment, the status, the label. The node's look at the PRs calls it.
    /// Never under the commander's lock: the marks are one flight at a time among themselves, and each write to a flight's row is one
    /// step (PIL338).
    /// </summary>
    public Task RetryMarksAsync(CancellationToken cancellationToken) => _marks.RetryAsync(cancellationToken);

    /// <summary>The recheck's closing label for a flight, chosen and written inside the marks' per-flight gate (PIL1898).</summary>
    public Task SetVerdictLabelAsync(string code, string path, int number, CancellationToken cancellationToken) => _marks.SetVerdictLabelAsync(code, path, number, cancellationToken);

    /// <summary>
    /// Keeps a flight's PR marks to what the node's look at the PR found: its conflicts and merge queue as labels, and its head
    /// and <c>pilot:</c> label as GitHub has them on the flight's row. Never under the commander's lock, as <see cref="RetryMarksAsync"/>.
    /// </summary>
    public Task NoteGitHubAsync(string code, PullRequest pr, bool queued, CancellationToken cancellationToken) => _marks.NoteAsync(code, pr, queued, cancellationToken);
}
