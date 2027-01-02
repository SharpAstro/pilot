using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>A second occurrence found: the task card raised for it, the words the watchtower is told, and the card (if any) that was the second occurrence.</summary>
public sealed record Repeat(string Key, CardRow Task, string Told, string? Second = null);

/// <summary>
/// PIL1285: finds a thing that happens a second time and turns it into one "find the cause" task, instead of a third press. Two
/// keys, both read from what the node already keeps: a card of the same kind on the same subject (open or closed, any bin but Handled)
/// twice within <see cref="Window"/>, and a <see cref="FailureLedger"/> signature twice on one flight within it. The task is a
/// Handled card (<see cref="CardKinds.RepeatTask"/>), so it does not push the person; it names both occurrences with their ids, times
/// and evidence. The same pair never opens a second task, open or closed: the pair is written into the task's detail and read back.
/// A third occurrence pairs with the second, so it has a task of its own (the first task's cause was not found). A look raises at most
/// one task per kind and subject (or signature and flight), for the newest pair, so a backlog found at once is one task. Only a
/// <see cref="FaultKinds">fault kind</see> counts (#1411): a scheduled card, a PR's lifecycle card, a question, a wait or the
/// investigator's own ring recurs by design (<see cref="RecurringKinds"/>), and a kind in neither list never pairs. A pair whose first
/// card was closed as superseded by the second (<see cref="LegCommander.SupersededOutcome"/>: a leg-cap card closed by its leg's
/// removal or by a further leg's card, or a PR's fix-cap card a newer review or a moved head overtook, #1761) is one decision and makes no task (#1493);
/// so is a stray-process pair whose first card closed <see cref="StraySweep.StillRunningOutcome"/>: the same process, still running,
/// is one event however often a live owner takes it over (#1759). So is a busy-process pair whose first card closed
/// <see cref="StraySweep.BuildRunningOutcome"/>: a compiler server computing on once the build ended (#2164). A job-idle card closed <see cref="JobRunner.NothingWaitsOutcome"/>
/// is left out altogether, as either card of a pair: nobody was held up any more, and a node that restarted may raise it again for
/// the same idle stretch (#2093). The second occurrence's card is told to the
/// watchtower with the task, once (the node's wakes).
/// </summary>
public sealed class RepeatDetector(NodeState state, FailureLedger failures, TimeProvider time)
{
    /// <summary>How far back an earlier occurrence counts.</summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// The card kinds a repeat counts for (#1411): faults, something that went wrong on the subject the card names and should not happen
    /// twice. Two cards of any other kind on one subject make no task. An allow-list, chosen by the owner: before it, a deny-list (#1386) let
    /// every unlisted kind pair, and turning autopilot on started eight Opus investigators, seven of them for cards meant to come back
    /// (pr-ready, digest). Every kind a Ring or For-you card can have is classed here or in <see cref="RecurringKinds"/>, which
    /// <c>RepeatDetectorTests.EveryRingAndForYouKindIsClassedOnce</c> holds against the card catalog, so a new kind counts only once it is
    /// classed. A kind raised only as Handled needs no class: the look never counts the Handled bin.
    /// </summary>
    public static IReadOnlySet<string> FaultKinds { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        // A worker, validator, reviewer or planner that failed, stalled or stopped, or a session that would not end. A start-cause card
        // (#191) stands in for the start-failed cards of every start one cause blocks, so it is a fault too: the same folder or node
        // blocking starts again after its card closed is a cause that came back.
        "worker-stopped", "worker-idle", "worker-ended", "worker-failed", "worker-missing", "worker-never-turned", "leg-failed",
        "review-stalled", "validation-stalled", "plan-stalled", "start-failed", CardKinds.StartCause, "stopped-uncommitted", "stopped-unpushed",
        "stray-session", "stop-unconfirmed",
        // A leg or flight that cannot go on as planned. A leg past its plan twice is a plan that missed twice (a superseded pair is one decision, #1493).
        "leg-no-go", "leg-cap", "next-step", "go-around-cap", "conflict-decision", "push-blocked", "push-diverged", "unpushed-head",
        "sibling-behind", "merged-hold", "holding-timeout", "move-failed", "duplicate-flights", "issue-left-open",
        // A review that does not converge, or a note left unmade.
        "review-notes-cap", "notes-unmade", "review-loop",
        // A merge or a landing that did not go through.
        "pr-checks-failed", "merge-dropped", "queue-dropped", "drop-unexplained", "lay-failed", "autopilot-merge-refused",
        "not-landed", "closed-with-work", "pr-ready-restore-failed",
        // A PR review or its fixer that failed.
        "pr-fix-pushed-unreviewed", "pr-fixer-work-held", "pr-review-lost", "pr-review-queue-refused", "pr-review-wait", "pr-review-queue-dropped",
        "pr-fix-failed", "pr-fix-capped", "pr-fix-ended", "pr-fix-follow-up-failed", "pr-fix-follow-up-conflict", "pr-recheck-failed", "pr-recheck-unsaid", "open-pr-review-failed",
        // The node, its watchtower, designer or jobs, or the machine it runs on.
        "watchtower-down", "watchtower-refused", "push-unsent", Watchtower.RemoteRefusedKind, "watchtower-churning", "watchtower-still-full", Compactor.RefusedKind, "store", "designer-say-failed",
        "node-down", "node-in-job", "node-restart-loop", "busy-process", "stray-process", "poller-caller", "toasts-broken", WatchdogWatch.Kind,
        "job-idle", "job-long", "job-told-unanswered", "job-untold",
        // A create cut off by a restart or a crash, or a successor node that did not start: neither is scheduled, so twice on one subject is a cause that came back (#2126).
        FlightCommander.CutOffCreateKind, NodeRestarter.FailedKind,
        // An idea's pictures GitHub refused, and refused again when they were sent once more.
        CardKinds.IdeaPictures,
        // The script review could not be made (no claude, a timeout, an unreadable answer): the same cause twice is one to find (#224).
        CardKinds.ScriptUnreviewed,
        // A repo or a design out of its limits.
        "pilot-md-too-long", "design-oversize",
        // The repo watch failing the same way three times in a row (#2090): failing again after its card closed is a cause that came back.
        RepoWatch.FailingCardKind,
    };

    /// <summary>
    /// The card kinds that come back by design and never count as a repeat (#1386, #1411): each is listed so that the class of every Ring and
    /// For-you kind is a decision, read in one place, and not the default of a kind nobody looked at.
    /// </summary>
    public static IReadOnlySet<string> RecurringKinds { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        // Scheduled, or once per usage window, limit or update.
        Digest.Kind, StartGate.WeekKind, TurnOutage.ModelCapCardKind, "account-limit", "turns-outage", LegCommander.GitHubUnreachableKind, "watchtower-stopped", "update",
        // A flight's or a PR's lifecycle: each comes again as the flight or the PR moves on. The whole pr-ready kind is one, "Its merge did not
        // go through" included; a repeated merge failure pairs through merge-dropped and queue-dropped.
        LegCommander.PrReady, "planned", "review-notes", "review-changes", "human-verification", "merged-under-leg", "flight-issue-closed", JobRunner.KeptEndedKind,
        "branch-kept", "adopt-at-risk", "overlap", "pr-review-ready", "pr-review-merge", "pr-review-waiting", "pr-fix-offer", PrReviews.PointsWaitingKind,
        "pr-fix-head-moved", "pr-closed-issue", "pr-recheck-conflicts", "pr-review-no-fixer", "follow-up-no-flight", "landed-follow-up-no-flight",
        // A question or a wait on a person, one card per ask.
        JobRunner.PausedKind, CardKinds.SessionWaiting, "worker-waiting", "owner-decision", "pr-review-design", "assistant-ask", "watchtower-ask", CardKinds.SessionAsk, CardKinds.PairAsked, CardKinds.PairReply, CardKinds.PairCode, CardKinds.RemoteAsk, CardKinds.FleetUnheard,
        // A planner's question, or its report that the flight has nothing to plan (#1929): a question to the person, one card per ask, not a fault.
        LegCommander.NothingToPlanKind, "planner-asks",
        // A flight made without all its needs (#255): the person's choice for that create (withdraw it or keep it), one card per create. Its
        // usual cause, GitHub not answering for the repo property, is outside the node, as the GitHub-unreachable card is.
        FlightCommander.NeedsUnreadKind,
        // A refused script is the review working: a session may hand over another script the review refuses, one card each (#224).
        CardKinds.ScriptRefused,
        "person-session", "idea-conflict", "idea-repo", "ready-to-lay", "maintenance-first-run", "reboot-ready",
        // A machine restart by Windows Update comes back by design (#1765).
        "machine-restart",
        // The person may keep the deny that removed a tool on purpose; the card then comes back after a day, a choice and not a fault.
        CardKinds.WatchtowerToolsMissing,
        // A budget or cap a person raises, or a condition outside the node: the disk, nuget.org, a machine busy with other work, a bench's tables.
        "over-budget", "ci-cap", "disk-low", "package-late", "job-bench-busy", "bench-result",
        // A failure's own alarm and investigation (the failure ledger pairs its signature itself), and the investigator's own rings.
        "failure-alert", "failure-investigation", Investigator.RingKind, Investigator.BoundKind,
    };

    private static string Pair(string first, string second) => $"[pair: {first} + {second}]";

    private static bool Has(IEnumerable<CardRow> tasks, string first, string second) =>
        tasks.Any(c => c.Detail?.Contains(Pair(first, second), StringComparison.Ordinal) == true);

    /// <summary>Whether a repeat task names <paramref name="cardId"/> as the second occurrence.</summary>
    public bool IsSecond(string cardId) =>
        state.Cards().Any(c => c.Kind == CardKinds.RepeatTask && c.Detail?.Contains($" + {cardId}]", StringComparison.Ordinal) == true);

    /// <summary>
    /// Whether a card is a second occurrence: a repeat task names it, or the newest counted card of its kind and subject before it, at
    /// most <see cref="Window"/> older, pairs with it, task or no task yet (the look and the node's press run on their own timers).
    /// With no <paramref name="card"/> the question is about a raise of this kind and subject now; an open card of them is the card such
    /// a raise returns, so it is the one asked about and never read as its own earlier one.
    /// </summary>
    public bool IsSecondOccurrence(string kind, string subject, CardRow? card = null)
    {
        var cards = state.CardsOf(kind, subject);
        card ??= cards.FirstOrDefault(c => c.State == CardState.Open);
        if (card is not null && IsSecond(card.Id))
        {
            return true;
        }
        var since = (card?.At ?? time.GetUtcNow()) - Window;
        var earlier = InOrder(cards.Where(c => Counts(c, since) && (card is null || Older(c, card)))).LastOrDefault();
        return earlier is not null && PairsWithTheNext(earlier);
    }

    // What makes two cards of one kind and subject one repeat, for the look and the question alike: which cards count at all,
    private static bool Counts(CardRow card, DateTimeOffset since) =>
        (card.Held is { By: CardHeld.Retry } held ? held.Bin : card.Bin) != CardBin.Handled && FaultKinds.Contains(card.Kind) && card.At >= since
        && !(card.Kind == JobRunner.IdleKind && card.Outcome == JobRunner.NothingWaitsOutcome);

    // their order,
    private static IEnumerable<CardRow> InOrder(IEnumerable<CardRow> cards) =>
        cards.OrderBy(c => c.At).ThenBy(c => c.Id, Comparer<string>.Create(CardIds.CompareWithinShape));

    private static bool Older(CardRow one, CardRow than) =>
        one.Id != than.Id && (one.At < than.At || one.At == than.At && CardIds.CompareWithinShape(one.Id, than.Id) < 0);

    // and whether the earlier one and the card after it are two events. PIL1493, #1761: a card closed as superseded (its leg removed, a
    // further leg's card raised, a PR's cap card overtaken by a newer review or head) and the card for what replaced it are one decision.
    private static bool PairsWithTheNext(CardRow earlier) =>
        earlier.Outcome?.StartsWith(LegCommander.SupersededOutcome, StringComparison.Ordinal) != true
        && earlier.Outcome?.StartsWith(StraySweep.StillRunningOutcome, StringComparison.Ordinal) != true
        && earlier.Outcome != StraySweep.BuildRunningOutcome;

    /// <summary>The words the watchtower is told for a task found earlier (a node that restarted before it said them).</summary>
    public static string TaskText(CardRow task) =>
        $"Find the cause, do not press again (task card {task.Id}): {task.Detail?.ReplaceLineEndings(" ").Trim()}";

    /// <summary>The card id a task names as the second occurrence, when it is a card (a failure pair has none).</summary>
    public static string? SecondCardOf(CardRow task)
    {
        var detail = task.Detail ?? "";
        var at = detail.LastIndexOf("[pair: ", StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }
        var plus = detail.IndexOf(" + ", at, StringComparison.Ordinal);
        var end = plus < 0 ? -1 : detail.IndexOf(']', plus);
        if (end < 0)
        {
            return null;
        }
        var id = detail[(plus + 3)..end];
        return CardIds.IsCardId(id) ? id : null;
    }

    /// <summary>One look: raises a task for each group whose newest pair has none yet, and returns them.</summary>
    public List<Repeat> Look()
    {
        var since = time.GetUtcNow() - Window;
        var cards = state.Cards();
        var tasks = cards.Where(c => c.Kind == CardKinds.RepeatTask).ToList();
        var found = new List<Repeat>();

        foreach (var group in cards.Where(c => Counts(c, since)).GroupBy(c => (c.Kind, c.Subject)))
        {
            var two = Newest(InOrder(group));
            if (two is null || Has(tasks, two[0].Id, two[1].Id) || !PairsWithTheNext(two[0]))
            {
                continue;
            }
            var evidence = two.Select(c => $"card {c.Id} ({c.State.ToString().ToLowerInvariant()}) raised {c.At.ToUniversalTime():yyyy-MM-dd HH:mm} UTC: {c.Title}{(string.IsNullOrWhiteSpace(c.Detail) ? "" : " | " + Cut(c.Detail))}").ToList();
            found.Add(Raise(group.Key.Kind, group.Key.Subject, two[0].Id, two[1].Id, evidence, FlightSubject(group.Key.Subject)));
        }

        foreach (var group in failures.All()
            .Where(r => r.Flight is { Length: > 0 } && r.At >= since)
            .GroupBy(r => (Flight: r.Flight ?? "", r.Signature)))
        {
            string Id(FailureRecord r) => $"{r.Signature}@{r.At.ToUniversalTime().ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture)}";
            var two = Newest(group.OrderBy(r => r.At));
            if (two is null || Has(tasks, Id(two[0]), Id(two[1])))
            {
                continue;
            }
            var evidence = two.Select(r => $"failure {Id(r)} seen at {r.Where} {r.At.ToUniversalTime():yyyy-MM-dd HH:mm} UTC, head {r.Head}, test {(r.Test.Length > 0 ? r.Test : "none")}: {Cut(r.Message)}").ToList();
            found.Add(Raise("failure", group.Key.Signature, Id(two[0]), Id(two[1]), evidence, Verbs.FlightTarget(group.Key.Flight)));
        }
        return found;
    }

    /// <summary>
    /// The newest two occurrences of a group, or null with fewer than two. A look pairs only these, so a backlog (the switch turned on
    /// over ten cards of one kind on one subject) is one task, not nine, and older pairs are never raised later: the newest pair is the
    /// one whose cause is still live, and the task names both its cards.
    /// </summary>
    private static List<T>? Newest<T>(IEnumerable<T> ordered)
    {
        var all = ordered.ToList();
        return all.Count < 2 ? null : all.GetRange(all.Count - 2, 2);
    }

    private Repeat Raise(string kind, string subject, string first, string second, List<string> evidence, string cardSubject)
    {
        var what = $"{kind} on {subject}";
        var detail = $"{what} came a second time within {Window.TotalHours:0} hours; find the cause, do not press again.\n{string.Join("\n", evidence)}\n{Pair(first, second)}";
        var task = state.RaiseCard(CardBin.Handled, CardKinds.RepeatTask, cardSubject, $"Find the cause: {what} happened twice", detail);
        return new Repeat($"repeat:{first}+{second}", task,
            $"Find the cause, do not press again: {what} happened a second time (task card {task.Id}). {string.Join(" ", evidence)} Look for what makes it recur and fix that; answering the second one the way the first was answered is a third press.",
            SecondCardOf(task));
    }

    private static string FlightSubject(string subject) =>
        subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) ? subject : Verbs.WatchtowerTarget;

    private static string Cut(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 200 ? line : line[..200] + "...";
    }
}
