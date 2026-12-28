using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Keeps each open PR-ready card's Merge choice saying where its PR's checks stand (green, amber, red on every client),
/// read from GitHub every <see cref="Interval"/>. The merge stays the controller's gate: this says how ready it is, it
/// decides nothing. A PR merged on GitHub itself (a person, another tool) is noticed too: its card closes and its flight
/// lands, as a merge through the card would; one closed without a merge closes its card.
/// </summary>
public sealed partial class PrChecks(NodeState state, IGitHub gitHub, TimeProvider time, FlightCommander? flights = null, LegCommander? legs = null) : BackgroundService
{
    // Reads of a flight's PR inside a look are answered from one read per repo (LookSnapshot); outside a look they go to GitHub as ever.
    private readonly IGitHub github = LookGitHub.Of(gitHub, state.PrPolls, state.PullRequestOf);

    /// <summary>Where this says what it would have said on stderr: the node's log (pilot #416), nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The recheck, told of a flight's own PR as this reads it: the read shows its labels, so the label is seen at once and at no call of its own. Null for one built without.</summary>
    public PrRecheck? Recheck { get; set; }

    // The PR as read by branch carries its labels (gh's pr view): the recheck label on it starts the recheck now.
    private void HandOver(FlightRow flight, PullRequest? pr)
    {
        if (Recheck is not null && pr is { Labels: { } labels } && pr.Number == flight.PullRequest && PrMarks.RepoOf(pr.Url) is { } repo)
        {
            Recheck.Noticed(repo, flight.RepoPath, pr.Number, labels.Contains(PilotMarks.Recheck, StringComparer.OrdinalIgnoreCase));
        }
    }

    // A PR head the node has tried to bring up to date (the base merged in): tried once, not every look.
    private readonly HashSet<string> _rebased = new(StringComparer.Ordinal);

    /// <summary>The heads the rebase-only look has acted on, by flight, head and whether a leg flew (<see cref="ResolveRebaseOnlyAsync"/>).</summary>
    private readonly HashSet<string> _rebaseOnlySeen = new(StringComparer.Ordinal);

    // A PR head whose failed checks were sent back as changes: once, not every look.
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);

    // When each head's failed runs were run again, so the leg is sent round only if they fail once more.
    private readonly Dictionary<string, DateTimeOffset> _rerunAt = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a reviewed PR's failed checks are run again once a head before its leg is sent round. A test that failed on one
    /// run and passed on the next (McpTests, UnreachableNodeTests, SettingsPageTests on 2026-10-27) was taken as the review asking for
    /// changes, and each cost a worker and a fresh review. A failure in a test the PR does not touch is filed as an investigation
    /// before the run is run again (<see cref="Investigations"/>). The node turns it on; off, a failure sends the leg round at once.
    /// </summary>
    public bool RerunFirst { get; set; }

    /// <summary>How long the runs started again are given to finish before a head still failing sends the leg round.</summary>
    public TimeSpan RerunGrace { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>The failures looked into: a failure in a test the PR does not touch is filed as an investigation. Null for one built without.</summary>
    public FailureInvestigations? Investigations { get; set; }

    /// <summary>
    /// What a failure under investigation does to its PR (PIL716): a first failure in a test the PR does not touch is retried once, a repeat
    /// puts the tower on alert and holds the flight. Null for one built without; the failure is then only filed (<see cref="Investigations"/>).
    /// </summary>
    public FailureAlerts? Alerts { get; set; }

    // The failures already looked into, by flight, head and place: once, not every look.
    private readonly HashSet<string> _investigated = new(StringComparer.Ordinal);

    // A failed run read and looked into before it is run again (which replaces its logs): once a head and place, and once more after the
    // retry, when its own result is read. A flight already held is not looked at.
    private async Task<FailureDecision> InvestigateAsync(FlightRow flight, int number, string head, string where, bool mergeGroup, CancellationToken cancellationToken, DateTimeOffset? removedAt = null)
    {
        var site = new FailureSite(flight.Repo, flight.RepoPath, number, flight.Code, head, where, flight.PullRequestUrl);
        if (Alerts is { } alerts)
        {
            return await alerts.LookAtRunAsync(site, mergeGroup, cancellationToken, removedAt);
        }
        if (Investigations is not null && _investigated.Add($"{flight.Code} {head} {where}"))
        {
            await Investigations.LookAtRunAsync(site, mergeGroup, cancellationToken);
        }
        return new FailureDecision(FailureAnswer.Unknown);
    }

    // A flight and head the node has asked to merge: once, not every look.
    private readonly HashSet<string> _autoMerged = new(StringComparer.Ordinal);

    // Each ask the node made of a flight and head (by the same key as _autoMerged), when, and the next one a passing refusal
    // allows: the node's own backoff on its TimeProvider, so no job sleeps for it (PIL864).
    private readonly Dictionary<string, MergeTries> _mergeTries = new(StringComparer.Ordinal);

    // The card of a refusal a person acts on outside the node (approve on GitHub), by the key above: once it is closed the node asks again.
    private readonly Dictionary<string, string> _refusedCards = new(StringComparer.Ordinal);

    // For tests: the keys above, so a test that the restore forgets them fails naming what it found, not on a reflection null.
    internal HashSet<string> AutoMergedKeys => _autoMerged;
    internal IReadOnlyCollection<string> RefusedCardKeys => _refusedCards.Keys;

    /// <param name="RateLimited">The last refusal was GitHub's rate limit: a budget freed before <paramref name="NextTry"/> ends the wait (#1550).</param>
    private sealed record MergeTries(List<DateTimeOffset> At, DateTimeOffset NextTry, bool RateLimited = false);

    /// <summary>GitHub's budget: a merge the rate limit refused is asked again as soon as it is freed, not only at the reset the refusal named.</summary>
    public GhBudget GhBudget { get; set; } = NodeTraffic.Shared.GhBudget;

    /// <summary>
    /// Whether a refused merge still waits: its backoff or reset has not come, and, for the rate limit, GitHub has not let the node back in
    /// since the last try (#1550: the reset a refusal named can be the next hour's while the node's own hold ends in minutes).
    /// </summary>
    private bool StillWaiting(MergeTries tries) =>
        time.GetUtcNow() < tries.NextTry && !(tries.RateLimited && tries.At is [.., var last] && GhBudget.FreedSince(last));

    /// <summary>
    /// The waits between the asks (the node's, and an armed merge's) while GitHub's refusal passes by itself (a 5xx, a busy
    /// queue, a branch to bring up to date): one after the first failure, one after the second. The third ask that still fails is a
    /// person's, so there is no wait after it: <see cref="PassingTriesBeforeRing"/>.
    /// </summary>
    public static readonly TimeSpan[] PassingBackoff = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(4)];

    /// <summary>The asks of a passing refusal after which the node rings: the third that still fails, one more than there are waits.</summary>
    public static readonly int PassingTriesBeforeRing = PassingBackoff.Length + 1;

    /// <summary>How long the loop waits between looks.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The clock the wait between looks runs on; the node's own time when null. Only the test harness sets it (so a test node looks again only when a test moves that clock); the live node never does.</summary>
    public TimeProvider? Pacing { get; set; }

    /// <summary>The card of a flight whose PR left its merge queue unmerged: why, and Merge to queue it again.</summary>
    public const string QueueDropped = "queue-dropped";

    private readonly TaskCompletionSource _firstLook = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once the first look the loop makes at start is over (it found something, failed, or the node stopped).
    /// A test node awaits it before it hands out its state, so that look never runs against a test's half-made state
    /// (MergedUnderLegTests on windows, run 40817578891: it landed a flight before the leg that should have kept it flying).
    /// </summary>
    public Task FirstLook => _firstLook.Task;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        // Merge entries a node that went away left open have no command behind them: they end before anything else is looked at.
        legs?.EndLeftMerges("the node restarted while it waited: merge again");
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    using (GhCallCounter.Scope("PrChecks"))
                    {
                        await LookAsync(stopping);
                    }
                    _firstLook.TrySetResult();
                    await Task.Delay(Interval, Pacing ?? time, stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _firstLook.TrySetResult();
                    await Error.WriteLineAsync($"pr checks: one look failed, looking again: {ex.Message}");
                    await Task.Delay(Interval, Pacing ?? time, stopping);
                }
            }
        }
        finally
        {
            _firstLook.TrySetResult();
        }
    }

    /// <summary>
    /// A flight whose every leg is done and whose PR merged on GitHub with no PR-ready card open (merged after a rebase by
    /// hand moved its head, its card dismissed): landed all the same. Four flights sat flying with their PRs merged and
    /// their stale conflict cards ringing (PIL32, PIL70, PIL74, PIL118, 2026-10-24).
    /// </summary>
    private async Task LandMergedWithoutCardAsync(CancellationToken cancellationToken)
    {
        if (flights is null)
        {
            return;
        }
        var carded = state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.PrReady).Select(c => c.Subject).ToHashSet(StringComparer.Ordinal);
        foreach (var flight in state.Flights().Where(f => f is { State: FlightState.Flying, PullRequest: not null } && !carded.Contains(Verbs.FlightTarget(f.Code))))
        {
            var legs = state.Legs(flight.Code);
            // A leg not done is looked at too: a PR that merged under it is rung and its work sent to a new PR, never landed.
            if (legs.Length == 0)
            {
                continue;
            }
            PullRequest? pr;
            try
            {
                pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A failed read (gh down, a network error) skips this flight for this look; it is read again at the next, and the rest of the look still runs (pilot #1338).
                await Error.WriteLineAsync($"pr checks: {flight.Code}'s PR could not be read: {ex.Message}");
                state.PrPolls.MarkDue(flight.RepoPath, flight.Branch);
                continue;
            }
            HandOver(flight, pr);
            if (pr is { State: "CLOSED" } && pr.Number == flight.PullRequest)
            {
                await ClosedUnmergedAsync(flight, pr.Number, cancellationToken);
                continue;
            }
            if (pr is not { State: "MERGED" } || pr.Number != flight.PullRequest)
            {
                continue;
            }
            try
            {
                await flights.LandAfterMergeAsync(flight.Code, pr.Head, cancellationToken);
            }
            catch (AlreadyLandingException)
            {
                // The landing under way lands the flight, or leaves it flying for the next look (pilot #1055).
                continue;
            }
            catch (FlightException ex)
            {
                if (MergedUnder(flight.Code))
                {
                    continue;
                }
                RaiseNotLanded(flight, pr.Number, pr.Head, ex);
            }
        }
    }

    /// <summary>The ring of a flight whose PR merged but whose landing was refused.</summary>
    internal const string NotLandedKind = "not-landed";

    /// <summary>
    /// A flight's PR merged on GitHub and landing the flight was refused: a ring saying the refusal's own reason (never "the title says
    /// why", which a cut title does not), with Land it, which tries the landing again as the merge did once the cause is dealt with.
    /// </summary>
    private void RaiseNotLanded(FlightRow flight, int number, string mergedHead, FlightException ex)
    {
        var subject = Verbs.FlightTarget(flight.Code);
        // Work of its own that missed the merge (a review-notes commit made after the PR was queued, PIL819): Land it would only be
        // refused again, so the one choice is the one that moves it on, a PR with that work; the flight lands when that one merges.
        if (ex is LeftOutCommitsException left)
        {
            var one = left.Commits.Count == 1;
            var what = one ? "1 commit" : $"{left.Commits.Count} commits";
            state.RaiseCard(CardBin.Ring, NotLandedKind, subject, $"{what} of {flight.Code} missed the merge of PR #{number}",
                $"{ex.Message}. The rest of the flight is in main. Open a PR with {(one ? "it" : "them")}: the node pushes the branch with main merged in and opens the PR, and the flight lands when that PR merges.",
                [new CardChoice { Label = $"Open a PR for {(one ? "it" : "them")}", Verb = Verbs.OpenPr, Target = subject }],
                summary: CardSummaries.LeftOut(flight.Code, number, left.Commits),
                cause: $"left-out:{number}:{mergedHead}:{left.Commits.Count}");
            return;
        }
        state.RaiseCard(CardBin.Ring, NotLandedKind, subject, $"{flight.Code} merged on GitHub but did not land",
            $"{ex.Message}. The PR is merged, so its branch is in the base; the flight stays flying until it is landed.",
            [new CardChoice { Label = "Land it", Verb = Verbs.Land, Target = subject, Args = [mergedHead] }],
            summary: CardSummaries.NotLanded(flight.Code, number, ex.Message, flight.Worktree),
            // The refusal's words in the title can change from look to look; the merge of this head is the cause (#853).
            cause: $"not-landed:{number}:{mergedHead}");
    }

    /// <summary>The landing found the PR merged under a leg and said so on its own ring: no second one.</summary>
    private bool MergedUnder(string code) => state.Flights().FirstOrDefault(f => f.Code == code)?.MergedHead is not null;

    /// <summary>
    /// A flight whose PR was closed without a merge. Nothing past its base in its plane (a rebase left it empty, its work
    /// having gone in another way): it lands, said on a Handled line. Work of its own: a ring, once, and it is not landed.
    /// PIL274's PR was closed so, and the flight stayed flying while reviewers were started on an empty PR.
    /// </summary>
    private async Task ClosedUnmergedAsync(FlightRow flight, int number, CancellationToken cancellationToken)
    {
        if (flights is null)
        {
            return;
        }
        var subject = Verbs.FlightTarget(flight.Code);
        IReadOnlyList<string>? own;
        try
        {
            own = await flights.LandIfNothingOfItsOwnAsync(flight.Code, cancellationToken);
        }
        catch (FlightException ex)
        {
            own = [ex.Message];
        }
        if (own is null)
        {
            state.RaiseCard(CardBin.Handled, ClosedLanded, subject, $"{flight.Code} landed",
                $"its PR #{number} was closed without a merge and its plane holds nothing past its base: its work is in");
            return;
        }
        // Once per closed PR, dismissed or not: a dismissal is the person's answer, and the look comes round every 30 s.
        var title = $"{flight.Code}'s PR #{number} was closed without a merge";
        if (state.Cards().Any(c => c.Kind == ClosedWithWork && c.Subject == subject && c.Title == title))
        {
            return;
        }
        state.RaiseCard(CardBin.Ring, ClosedWithWork, subject, title,
            own.Count > 0
                ? $"its plane still holds {own.Count} commit{(own.Count == 1 ? "" : "s")} not in its base: {string.Join("; ", own)}. Reopen the PR, or open a new one for that work, then land the flight"
                : "its plane cannot be read: reopen the PR, or land the flight by hand once its work is safe");
    }

    /// <summary>The Handled line of a flight landed because its closed PR left nothing of its own.</summary>
    internal const string ClosedLanded = "closed-landed";

    /// <summary>The ring of a flight whose PR was closed with work of its own still in its plane.</summary>
    internal const string ClosedWithWork = "closed-with-work";

    /// <summary>Puts when the flight's PR joined GitHub's queue and the queue's check timeout on its live merge entry, or takes them off; written only on a change.</summary>
    private void NoteQueueTime(string code, DateTimeOffset? since, int? timeout)
    {
        if (state.Merges().FirstOrDefault(m => m.Flight == code && m.State is not (MergeEntryState.Merged or MergeEntryState.Dropped)) is { } entry
            && (entry.InQueueSince != since || entry.QueueTimeoutMinutes != (since is null ? null : timeout)))
        {
            state.PutMerge(entry with { InQueueSince = since, QueueTimeoutMinutes = since is null ? null : timeout });
        }
    }

    /// <summary>The Handled line of a PR the node queued again after the queue's check timeout dropped it (#867).</summary>
    public const string QueueTimeoutRequeuedKind = "queue-timeout-requeued";

    /// <summary>Whether GitHub took a PR out of its merge queue for the queue's check timeout (<c>CHECKS_TIMED_OUT</c>), not for a failed check.</summary>
    internal static bool IsCheckTimeout(string? reason) =>
        reason is { Length: > 0 } r && (r.Contains("TIMED_OUT", StringComparison.OrdinalIgnoreCase) || r.Contains("timed out", StringComparison.OrdinalIgnoreCase) || r.Contains("timeout", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A drop for the queue's check timeout (pilot #867): no check failed, the group's checks waited for a runner or ran past the queue's limit (#1599's
    /// merge-group run never left "queued" in 45 minutes while the account's runners were taken). It is queued again by the node once at that head, said
    /// on a Handled line; a second timeout drop at the same head rings the person, who sees whether CI is saturated or a check hangs, and the node queues
    /// it no more. Each removal is answered once: the flight keeps the head and removal time it answered.
    /// </summary>
    private async Task QueueAgainAfterTimeoutAsync(FlightRow flight, int number, string head, DateTimeOffset removedAt, string subject, CancellationToken cancellationToken)
    {
        var mark = $"{head}@{removedAt:O}";
        var answered = state.Flights().FirstOrDefault(f => f.Code == flight.Code)?.QueueTimeoutRequeued;
        if (answered == mark)
        {
            return;
        }
        var line = $"{flight.Code}'s PR #{number}";
        if (answered is { } earlier && earlier.StartsWith(head + "@", StringComparison.Ordinal))
        {
            state.UpdateFlight(flight.Code, f => f with { QueueTimeoutRequeued = mark });
            state.CloseHeldCards(subject, QueueDropped);
            state.RaiseCard(CardBin.ForYou, QueueDropped, subject, $"{line} left the merge queue for its check timeout a second time",
                $"GitHub took it out of the queue for the queue's check timeout again at {CommitRefs.Short(head)}: no check failed, its checks waited for a runner or ran past the queue's limit. The node queued it again after the first time and does not a second time. See whether the account's runners are saturated (runs queued with none in progress) or a check hangs, then queue it again.",
                [new CardChoice { Label = "Queue the merge again", Verb = Verbs.Merge, Target = subject, Args = [head] }], link: flight.PullRequestUrl,
                summary: $"{line} timed out in the merge queue twice at the same head, with no check failed. Queue it again once CI has room.",
                cause: $"queue-timeout:{number}:{removedAt:O}");
            return;
        }
        var outcome = await LegCommander.LandPrAsync(github, flight.RepoPath, number, head, legs?.Models.MergeMethod ?? "squash", cancellationToken);
        if (outcome.Kind == LandKind.RetryLater)
        {
            return;
        }
        state.UpdateFlight(flight.Code, f => f with { QueueTimeoutRequeued = mark });
        if (outcome.Done)
        {
            state.RaiseCard(CardBin.Handled, QueueTimeoutRequeuedKind, subject, $"{line} was queued again after the merge queue's check timeout",
                $"GitHub took it out of the queue for the queue's check timeout at {CommitRefs.Short(head)}: no check failed, its checks waited for a runner or ran past the queue's limit. The node queued it again, once at this head; a second timeout drop here rings you.",
                link: flight.PullRequestUrl);
            return;
        }
        state.CloseHeldCards(subject, QueueDropped);
        state.RaiseCard(CardBin.ForYou, QueueDropped, subject, $"{line} left the merge queue for its check timeout",
            $"GitHub took it out of the queue for the queue's check timeout at {CommitRefs.Short(head)}, and queueing it again was refused: {outcome.Said ?? "no reason given"}.",
            [new CardChoice { Label = "Queue the merge again", Verb = Verbs.Merge, Target = subject, Args = [head] }], link: flight.PullRequestUrl,
            summary: $"{line} timed out in the merge queue and could not be queued again. Queue it again once that is dealt with.",
            cause: $"queue-timeout:{number}:{removedAt:O}");
    }

    /// <summary>
    /// Every flight whose PR is done and open, as its merge queue has it. A merge through a queue only queues the PR, and the
    /// merge card closes then: the flight lands when the queue's checks pass, and when they fail GitHub takes the PR out of
    /// the queue and nothing said so (#214). Its place in the queue is kept on the flight for every client to show, and a PR
    /// that left the queue unmerged is a For-you card saying why, with Merge to queue it again; once a removal, and closed when
    /// it is queued again or lands.
    /// </summary>
    private async Task LookAtQueuesAsync(CancellationToken cancellationToken)
    {
        var carded = state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.PrReady).Select(c => c.Subject).ToHashSet(StringComparer.Ordinal);
        foreach (var flight in state.Flights().Where(f => f is { State: FlightState.Flying, PullRequest: not null, OnHold: null }))
        {
            var flown = state.Legs(flight.Code);
            if (flown.Length == 0 || flown.Any(l => l.State != LegState.Done))
            {
                continue;
            }
            if (flight.PullRequest is not { } number)
            {
                continue;
            }
            var queue = await github.MergeQueueAsync(flight.RepoPath, number, cancellationToken);
            var baseBranch = flight.Base.StartsWith("origin/", StringComparison.Ordinal) ? flight.Base["origin/".Length..] : flight.Base;
            // An armed flight on a base with a merge queue says the queue builds it on the latest base, so GitHub's out-of-date banner
            // does not read as something stuck. Said whether or not the PR is behind: it costs no call.
            var said = queue is { State: "OPEN", Queued: true } ? queue.Position is { } position ? $"in the merge queue, position {position}" : "in the merge queue"
                : state.Flights().FirstOrDefault(f => f.Code == flight.Code)?.MergeWhenGreen is not null
                    ? queue is not null ? $"merges once its checks pass: the merge queue builds it on the latest {baseBranch}" : "merges once its checks pass"
                    : null;
            // Only a flying flight takes the note: one that landed while the question was out must not get a stale note back.
            state.UpdateFlight(flight.Code, f => f.State == FlightState.Flying && f.MergeQueue != said ? f with { MergeQueue = said } : null);
            if (queue is { State: "CLOSED" })
            {
                legs?.EndLeftQueue(flight.Code, $"#{number} was closed unmerged");
            }
            if (queue is not { State: "OPEN" })
            {
                continue;
            }
            var subject = Verbs.FlightTarget(flight.Code);
            // How long the PR has been in GitHub's queue, against the queue's check timeout, is put on its merge entry for `pilot merges` (#867).
            var timeout = queue.Queued ? await github.QueueCheckTimeoutAsync(flight.RepoPath, baseBranch, cancellationToken) : null;
            NoteQueueTime(flight.Code, queue.Queued ? queue.JoinedAt : null, timeout);
            if (queue.Queued)
            {
                state.CloseCardsThatWentThrough(subject, "queued again", QueueDropped);
                legs?.QueuedAgain(flight.Code);
                continue;
            }
            // A removal the node made itself, to push new commits (PIL836), is no card: its merge entry ends, and the merge is offered
            // again once a fresh review of the new head passes. Told by the PR and the removal's time, as GitHub reads the PR at the pushed head by now.
            if (queue.RemovedAt is { } ownRemoval && legs?.DequeuedByNode(flight.Code, number, ownRemoval) == true)
            {
                legs.EndLeftQueue(flight.Code, $"the node took #{number} out of the merge queue to push new commits");
                continue;
            }
            // A removal at or before the node's push of this head belongs to an earlier head (#1407): nothing is done at the new head.
            if (queue.RemovedAt is { } earlier && legs?.RemovalPredatesHead(flight.Code, queue.Head, earlier) == true)
            {
                legs.EndLeftQueue(flight.Code, $"GitHub's removal of #{number} from the merge queue was an earlier head's, not {CommitRefs.Short(queue.Head)}'s", queue.Head);
                continue;
            }
            // GitHub's queue let it go unmerged: its merge entry ends, and the repo's later entries move up. Merge asks it again.
            if (queue.RemovedAt is not null && !string.Equals(queue.RemovedReason, "merged", StringComparison.OrdinalIgnoreCase))
            {
                legs?.EndLeftQueue(flight.Code, $"GitHub took #{number} out of the merge queue unmerged: {(queue.RemovedReason is { Length: > 0 } removed ? removed : "no reason given")}");
            }
            // Dropped for the queue's check timeout: no check failed, so there is nothing to investigate (#867).
            if (queue.RemovedAt is { } timedOut && IsCheckTimeout(queue.RemovedReason))
            {
                // Only at the head a passed review read: one pushed since, or in review again, is offered once it passes.
                if (LegCommander.PassedAt(flight, queue.Head))
                {
                    await QueueAgainAfterTimeoutAsync(flight, number, queue.Head, timedOut, subject, cancellationToken);
                }
                continue;
            }
            // Taken out on a failed queue run: a failing test the PR does not touch is an investigation, filed whether or not a card says so.
            var failure = new FailureDecision(FailureAnswer.Unknown);
            if (queue.RemovedAt is not null && !string.Equals(queue.RemovedReason, "merged", StringComparison.OrdinalIgnoreCase)
                && queue.RemovedReason?.Contains("conflict", StringComparison.OrdinalIgnoreCase) != true)
            {
                failure = await InvestigateAsync(flight, number, queue.Head, FailureWhere.Queue, mergeGroup: true, cancellationToken, queue.RemovedAt);
            }
            // Its failed checks are being run again: the card waits for their result, which is a removal of its own (#2220).
            if (failure.Answer == FailureAnswer.Retrying)
            {
                continue;
            }
            // The tower is on alert for this failure and the flight is held for it: it is not queued again and no card asks for that.
            if (failure.Held)
            {
                continue;
            }
            // A first failure in a test the PR does not touch is queued again once at the same head, so the PR is not blocked.
            if (failure is { Answer: FailureAnswer.Retry, Finding: { } retry } && Alerts is { } alerts && LegCommander.PassedAt(flight, queue.Head)
                && await RequeueOnceAsync(alerts, flight, number, queue.Head, retry, cancellationToken))
            {
                continue;
            }
            // Its PR-ready card offers the merge already; a removal it has been carded for is not carded again.
            if (queue.RemovedAt is not { } removedAt || string.Equals(queue.RemovedReason, "merged", StringComparison.OrdinalIgnoreCase) || carded.Contains(subject)
                || state.Cards().Any(c => c.Kind == QueueDropped && c.Subject == subject && c.At >= removedAt))
            {
                continue;
            }
            // Taken out for a conflict with its base (main moved while it waited): Merge would only be refused again. The
            // base is merged into the plane and it is reviewed afresh, which offers the merge again, as a PR found conflicting is (PIL207's
            // #238, SE1 2026-10-25: a For-you card offered Merge on a merge_conflict).
            if (queue.RemovedReason?.Contains("conflict", StringComparison.OrdinalIgnoreCase) == true && legs is not null)
            {
                if (_rebased.Add($"{flight.Code} {queue.Head}"))
                {
                    // Nothing to merge in: found out why before anything is queued again (laid on its base, or rung once).
                    if (await legs.HandleConflictDropAsync(flight.Code, queue.Head, removedAt, cancellationToken))
                    {
                        continue;
                    }
                    if (await legs.BringUpToDateAsync(flight.Code, cancellationToken) is { } notUpdated)
                    {
                        // A worker resolves it and nothing rings: a flying leg's worker is told, else the last leg goes round with the brief (#344 rang for one, 2026-10-27).
                        await HandConflictOverInSweepAsync(flight.Code, notUpdated, cancellationToken);
                    }
                    else
                    {
                        state.RaiseCard(CardBin.Handled, QueueDropped, subject, $"{flight.Code}'s PR #{number} left the merge queue on a conflict",
                            "The node brought it up to date with its base and has it reviewed again; nothing to do.");
                    }
                }
                continue;
            }
            var why = queue.RemovedReason is { Length: > 0 } reason ? reason : "no reason given";
            state.CloseHeldCards(subject, QueueDropped);
            state.RaiseCard(CardBin.ForYou, QueueDropped, subject, $"{flight.Code}'s PR #{number} left the merge queue unmerged",
                $"GitHub took it out of the queue ({why}) after the node queued it. The PR page says which check failed, or what the queue met.",
                [new CardChoice { Label = "Queue the merge again", Verb = Verbs.Merge, Target = subject, Args = [queue.Head] }], link: flight.PullRequestUrl,
                summary: $"GitHub took it out of the merge queue: {LegCommander.OneLine(why)}. Once that is dealt with, queue it again.",
                // The reason is no longer in the title, so what a dismissal is remembered by is this removal itself (#853).
                cause: $"queue-dropped:{number}:{removedAt:O}");
        }
    }

    // A queue removal queued again through the landing routine, once, with a line naming the investigation. False when GitHub refused (the
    // card of the removal is raised as before) or did not answer (asked again at the next look).
    private async Task<bool> RequeueOnceAsync(FailureAlerts alerts, FlightRow flight, int number, string head, FailureFinding finding, CancellationToken cancellationToken)
    {
        var site = new FailureSite(flight.Repo, flight.RepoPath, number, flight.Code, head, FailureWhere.Queue, flight.PullRequestUrl);
        var outcome = await alerts.RequeueAsync(flight.RepoPath, number, head, cancellationToken);
        if (outcome.Kind == LandKind.RetryLater)
        {
            return true;
        }
        alerts.MarkRetried(site, finding);
        if (!outcome.Done)
        {
            return false;
        }
        alerts.SayRetried(site, finding, outcome.Kind switch
        {
            LandKind.Merged => $"merged at {CommitRefs.Short(head)}",
            LandKind.Armed => $"merge armed at {CommitRefs.Short(head)}",
            _ => $"queued again at {CommitRefs.Short(head)}",
        });
        return true;
    }

    /// <summary>
    /// Every flying flight's open PR with a review, read once: a conflict is its <c>pilot: conflicts</c> label and the merge
    /// queue its <c>pilot: queued</c>, and the PR's head and <c>pilot:</c> label as GitHub has them go on the flight's row, with
    /// where they differ from what the node set (a label taken off by hand, a head moved since the review read it). Read after
    /// the retry of what GitHub refused, so what that wrote is in what is read.
    /// </summary>
    private async Task LookAtMarksAsync(CancellationToken cancellationToken)
    {
        if (legs is null)
        {
            return;
        }
        foreach (var flight in state.Flights().Where(f => f is { State: FlightState.Flying, PullRequest: not null, Review: not null, OnHold: null }))
        {
            PullRequest? pr;
            try
            {
                pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
            }
            catch (FlightException ex)
            {
                // One PR GitHub would not say is not a reason to skip the others'.
                await Error.WriteLineAsync($"pr checks: {flight.Code}'s PR could not be read: {ex.Message}");
                continue;
            }
            if (pr is not null && pr.Number == flight.PullRequest)
            {
                await legs.NoteGitHubAsync(flight.Code, pr, state.Flights().FirstOrDefault(f => f.Code == flight.Code)?.MergeQueue?.StartsWith("in the merge queue", StringComparison.Ordinal) == true, cancellationToken);
                await ResolveConflictsAsync(flight.Code, pr, cancellationToken);
                await ResolveRebaseOnlyAsync(flight.Code, pr, cancellationToken);
            }
        }
    }

    private async Task<string?> ChecksFailedOnceAsync(string code, string head, CancellationToken cancellationToken)
    {
        if (legs is null)
        {
            return null;
        }
        var why = await legs.ChecksFailedAsync(code, head, cancellationToken);
        if (LegCommander.IsNotSent(why))
        {
            // Nothing was sent: the head is not kept as tried, so the next look asks again; no card either.
            _failed.Remove($"{code} {head}");
            return null;
        }
        return why;
    }

    /// <summary>
    /// A flying flight whose legs are all done and whose PR's checks fail on its head goes around by itself, whatever its review state but
    /// one still reading that head (PIL270): rerun first and investigations as on the PR-ready card path, then the last leg is sent round
    /// with the failing lines, once a head. A flight with a PR-ready or merge-failed card or an armed merge is left to those paths.
    /// </summary>
    private async Task SendRedCiRoundsAsync(HashSet<string> armedAtStart, CancellationToken cancellationToken)
    {
        if (legs is null)
        {
            return;
        }
        var cardSubjects = state.Cards(openOnly: true).Where(c => c.Kind is LegCommander.PrReady or LegCommander.MergeFailed).Select(c => c.Subject).ToHashSet(StringComparer.Ordinal);
        foreach (var flight in state.Flights().Where(f => f is { State: FlightState.Flying, PullRequest: not null, OnHold: null, MergeWhenGreen: null, MergeQueue: null }
            && !armedAtStart.Contains(f.Code) && !state.Merges().Any(m => m.Flight == f.Code) && f.Review is not { State: ReviewState.Reviewing } && !cardSubjects.Contains(Verbs.FlightTarget(f.Code))).ToList())
        {
            // A round or a review being started is no look's to answer beside: asked again at the next look (pilot #1897).
            if (state.Legs(flight.Code) is not { Length: > 0 } flown || flown.Any(l => l.State != LegState.Done) || legs.IsMerging(flight.Code) || legs.Starting(flight.Code))
            {
                continue;
            }
            try
            {
                if (flight.PullRequest is not { } number)
                {
                    continue;
                }
                var pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
                if (pr is not { State: "OPEN" } || pr.Number != number || pr.Head.Length == 0 || _failed.Contains($"{flight.Code} {pr.Head}"))
                {
                    continue;
                }
                // The CI word: the node's own pilot/review status is no red CI (pilot #1897).
                var checks = await github.ChecksSummaryAsync(flight.RepoPath, number, cancellationToken);
                if (checks?.Ci != ChoiceStatus.Failing)
                {
                    continue;
                }
                if (await legs.OutsideReviewOnlyAsync(flight, number, CommitRefs.Short(pr.Head), cancellationToken))
                {
                    continue;
                }
                if (await legs.NetworkRerunAsync(flight, number, CommitRefs.Short(pr.Head), cancellationToken))
                {
                    // A network error in a setup step is run again once, never sent round or investigated (pilot #1992).
                    continue;
                }
                var failure = await InvestigateAsync(flight, number, pr.Head, FailureWhere.Ci, mergeGroup: false, cancellationToken);
                if (failure.Held || await RerunningAsync(flight, number, pr.Head, failure, cancellationToken))
                {
                    continue;
                }
                if (_failed.Add($"{flight.Code} {pr.Head}") && await ChecksFailedOnceAsync(flight.Code, pr.Head, cancellationToken) is { } why)
                {
                    var failChoices = legs.ChecksFailedChoices(flight.Code, pr.Head, number);
                    var failedCheck = checks.FailedName;
                    state.RaiseCard(CardBin.Ring, "pr-checks-failed", Verbs.FlightTarget(flight.Code), LegCommander.ChecksFailedTitle(flight.Code, number, failedCheck, why), why, failChoices, link: pr.Url,
                        summary: legs.ChecksFailedSummary(flight.Code, number, why, failChoices));
                }
            }
            catch (FlightException ex)
            {
                await Error.WriteLineAsync($"pr checks: {flight.Code}'s red CI could not be looked at: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// A flight's PR that conflicts with its base, whatever its review said and with no merge card open (those are updated
    /// from the card): the base merged in by the node, once a head, while no leg flies and no reviewer reads; a merge that conflicts
    /// is a worker's to resolve (<see cref="HandConflictOverAsync"/>), and so is a conflict found while a leg flies: its worker is told to
    /// merge the base in, as the node merges nothing into a plane a worker is changing. Only a passed PR's card did this, so a PR that
    /// conflicted under a review asking for changes, or still flying, sat DIRTY until someone said so (#339, #340, 2026-10-27).
    /// </summary>
    private async Task ResolveConflictsAsync(string code, PullRequest pr, CancellationToken cancellationToken)
    {
        if (legs is null || pr.Mergeable != "CONFLICTING"
            || state.Flights().FirstOrDefault(f => f.Code == code) is not { State: FlightState.Flying, Review: { State: not ReviewState.Reviewing }, PullRequest: { } number } flight
            || number != pr.Number
            || state.Legs(code) is not { Length: > 0 } flown || flown.Any(l => l.State is not (LegState.Done or LegState.Flying))
            || state.Cards(openOnly: true).Any(c => c.Kind is LegCommander.PrReady or LegCommander.MergeFailed && c.Subject == Verbs.FlightTarget(code))
            || !_rebased.Add($"{code} {pr.Head}"))
        {
            return;
        }
        if (flown.Any(l => l.State == LegState.Flying))
        {
            await HandConflictOverInSweepAsync(code, $"GitHub reports the PR conflicting with {flight.Base}", cancellationToken);
            return;
        }
        if (await legs.BringUpToDateAsync(flight.Code, cancellationToken) is { } why)
        {
            await HandConflictOverInSweepAsync(code, why, cancellationToken);
        }
    }

    /// <summary>
    /// A flight's PR that GitHub calls mergeable but not rebaseable, on a base that merges by rebase (a merge of the base that resolved a
    /// conflict cannot be replayed by rebase; pilot #1299), with the guards of <see cref="ResolveConflictsAsync"/>, once a head. It is left
    /// alone while the flight is not Flying, while its review is Reviewing, while a leg is neither Done nor Flying, and while an open
    /// <see cref="LegCommander.PrReady"/> or <see cref="LegCommander.MergeFailed"/> card names it: a PR handed to the person to merge, or whose
    /// merge failed, is the person's, and reshaping it under them would move the head they are looking at. Otherwise, between
    /// legs the node reshapes the branch (rebased, else laid as one commit, lease-pushed); while a leg flies it pushes nothing and says
    /// the PR is rebase-only and handled. A real conflict (CONFLICTING) is <see cref="ResolveConflictsAsync"/>'s, and a squash base never reaches here.
    /// </summary>
    private async Task ResolveRebaseOnlyAsync(string code, PullRequest pr, CancellationToken cancellationToken)
    {
        if (legs is null || pr.Mergeable != "MERGEABLE" || pr.Rebaseable != false
            || state.Flights().FirstOrDefault(f => f.Code == code) is not { State: FlightState.Flying, Review: { State: not ReviewState.Reviewing }, PullRequest: { } number }
            || number != pr.Number
            || state.Legs(code) is not { Length: > 0 } flown || flown.Any(l => l.State is not (LegState.Done or LegState.Flying))
            || state.Cards(openOnly: true).Any(c => c.Kind is LegCommander.PrReady or LegCommander.MergeFailed && c.Subject == Verbs.FlightTarget(code)))
        {
            return;
        }
        var flying = flown.Any(l => l.State == LegState.Flying);
        if (!_rebaseOnlySeen.Add($"{code} {pr.Head} {flying}"))
        {
            return;
        }
        try
        {
            await legs.ReshapeRebaseOnlyAsync(code, pr.Head, flying, cancellationToken);
        }
        catch (FlightException ex)
        {
            // The shape rang for itself (LayFailedKind); the same head is not tried again.
            await Error.WriteLineAsync($"pr checks: {code}'s rebase-only PR could not be reshaped: {ex.Message}");
        }
    }

    /// <summary>
    /// The node's merge of the base into a flight conflicted: a worker resolves it and nothing rings. A leg flying on the plane is told
    /// to merge the base in; with none flying, the last leg goes round with the conflict brief (<see cref="LegCommander.ResolveConflictAsync"/>,
    /// once for each head of the base). Null when a worker is on it; else why none could be.
    /// </summary>
    private async Task<string?> HandConflictOverAsync(string code, string why, CancellationToken cancellationToken) =>
        legs is not null ? await legs.ResolveConflictAsync(code, why, cancellationToken) : "this node holds no way to resolve a conflict";

    /// <summary>
    /// <see cref="HandConflictOverAsync"/> for a sweep, which has no caller to refuse: a conflict no worker could be put on is said on the
    /// node's log, never to a person (the conflict is the node's own work), so it is not lost where a sweep would otherwise drop the reason.
    /// Not retried by the sweep until the PR head moves, even when the cause was transient (a flying worker that could not be told just now):
    /// the callers' <c>_rebased</c> gate is spent per head on purpose, since a retry on every sweep would fetch and merge-test the plane
    /// each time and repeat the log line for causes that do not pass (the last leg failed, no flying plane). Other paths do retry: the leg's
    /// own end (Finish) and a new base head both reach <see cref="LegCommander.ResolveConflictAsync"/> again, which sends once per base head only after a success.
    /// </summary>
    private async Task HandConflictOverInSweepAsync(string code, string why, CancellationToken cancellationToken)
    {
        if (await HandConflictOverAsync(code, why, cancellationToken) is { } noWorker)
        {
            await Error.WriteLineAsync($"pr checks: no worker could be put on {code}'s conflict with its base: {noWorker}");
        }
    }

    /// <summary>
    /// Whether the head's failed checks are being run again, so its leg is not sent round yet: started now, once a head, or
    /// started less than <see cref="RerunGrace"/> ago. False when <see cref="RerunFirst"/> is off, GitHub ran none again, or
    /// the grace has passed and they still fail.
    /// </summary>
    private async Task<bool> RerunningAsync(FlightRow flight, int number, string head, FailureDecision failure, CancellationToken cancellationToken)
    {
        // Narrowed to the rule that a failure in a test the PR does not touch is retried once: a failure in a test it does touch is the PR's
        // own to fix, so it is not run again and its leg goes around.
        if (!RerunFirst || failure.Answer == FailureAnswer.Touched)
        {
            return false;
        }
        var key = $"{flight.Code} {head}";
        var now = time.GetUtcNow();
        // The fix may be only in the plane (#1570): a rerun then runs the head GitHub holds, which lacks it. Nothing is rerun or marked, the
        // leg is not sent round (true), and its card says what to push; once the plane is up the sweep reaches the rerun below as before.
        if (!_rerunAt.ContainsKey(key) && failure.Answer != FailureAnswer.Retrying && legs is not null && await legs.UnpushedHeadAsync(flight, cancellationToken) is not null)
        {
            return true;
        }
        if (_rerunAt.TryGetValue(key, out var at))
        {
            return now - at < RerunGrace;
        }
        // Run again by an earlier node, and its result is not in yet: not run a second time.
        if (failure.Answer == FailureAnswer.Retrying)
        {
            return true;
        }
        _rerunAt[key] = now;
        try
        {
            var runs = await github.RerunFailedChecksAsync(flight.RepoPath, number, cancellationToken);
            if (runs == 0)
            {
                return false;
            }
            if (failure is { Answer: FailureAnswer.Retry, Finding: { } finding } && Alerts is { } alerts)
            {
                // The line names the investigation and the test; a second failure of it at this head is the repeat that puts the tower on alert.
                var site = new FailureSite(flight.Repo, flight.RepoPath, number, flight.Code, head, FailureWhere.Ci, flight.PullRequestUrl);
                alerts.MarkRetried(site, finding);
                alerts.SayRetried(site, finding, $"{runs} failed {(runs == 1 ? "run" : "runs")} running again");
                return true;
            }
            state.RaiseCard(CardBin.Handled, "checks-rerun", Verbs.FlightTarget(flight.Code), $"{flight.Code}'s PR #{number}: {runs} failed {(runs == 1 ? "run" : "runs")} running again",
                $"once at {CommitRefs.Short(head)}, before its leg is sent round: a failure in a test the PR does not touch is a bug with a cause to find, filed as an investigation, and is no go-around");
            return true;
        }
        catch (FlightException)
        {
            return false;
        }
    }

    /// <summary>The card of a flight whose merge waited for its checks and was dropped: why, and Merge to ask again. Raised only when no card was showing the armed merge.</summary>
    public const string MergeDropped = "merge-dropped";

    // Drops the arm this look read, on the row as it is now (#2215): one set meanwhile, as on a newly laid head, stays.
    private void Disarm(FlightRow read) =>
        state.UpdateFlight(read.Code, f => f.MergeWhenGreen is { } armed && read.MergeWhenGreen is { } seen && armed.SequenceEqual(seen)
            ? f with { MergeWhenGreen = null }
            : null);

    /// <summary>
    /// Each merge pressed while its PR's checks ran (<see cref="FlightRow.MergeWhenGreen"/>), the card that armed it kept up to
    /// date with how many checks are done: merged, or queued, once they pass on the head reviewed, as the person asked; when
    /// they fail, the head moves or the PR closes the merge is dropped, so it never waits on what will not come. The card
    /// showing it turns to say which check failed (<see cref="LegCommander.ShowMergeFailed"/>); with none, a For-you card says why.
    /// </summary>
    private async Task MergeWhenGreenAsync(CancellationToken cancellationToken)
    {
        var armedFlights = state.Flights().Where(f => f is { State: FlightState.Flying, MergeWhenGreen: [_, _, ..], PullRequest: not null, OnHold: null }).ToList();
        // The tries of an armed head are kept only while that head is still armed: one that moved, landed or was dropped has no later
        // look to remove its key, so it is pruned here rather than kept for the life of the node.
        var live = armedFlights.Select(f => f.MergeWhenGreen is [var armedHead, ..] ? $"armed {f.Code} {armedHead}" : null).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var stale in _mergeTries.Keys.Where(k => k.StartsWith("armed ", StringComparison.Ordinal) && !live.Contains(k)).ToList())
        {
            _mergeTries.Remove(stale);
        }
        foreach (var flight in armedFlights)
        {
            if (flight is not { MergeWhenGreen: [var head, var method, ..], PullRequest: { } number })
            {
                continue;
            }
            var how = flight.MergeWhenGreen.ElementAtOrDefault(2) is { Length: > 0 } who ? who : null;
            var byRules = flight.MergeWhenGreen[^1] == LegCommander.ArmedByRules;
            var native = how == LegCommander.ArmedByGitHub;
            var subject = Verbs.FlightTarget(flight.Code);
            var pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
            if (pr is { State: "MERGED" } && pr.Number == number)
            {
                // Merged, by GitHub's auto-merge or from outside: the card below closes as merged and the flight lands. Nothing
                // here merges it a second time.
                Disarm(flight);
                continue;
            }
            var moved = pr is { State: "OPEN" } && pr.Number == number && !string.Equals(pr.Head, head, StringComparison.OrdinalIgnoreCase);
            string? dropped = pr is null || pr.Number != number || pr.State != "OPEN" ? $"#{number} is no longer open"
                : moved ? $"#{number}'s head is {(legs is null ? $"newer than the review ({CommitRefs.Short(pr.Head)} · reviewed {CommitRefs.Short(head)})" : await legs.MovedHeadWordsAsync(flight, head, pr.Head, cancellationToken))}, moved while its checks ran: look at what is new, then merge again"
                : null;
            // What GitHub says of the PR is what the card says of the merge: an auto-merge somebody turned off on the PR page, or a
            // merge GitHub blocks (a review required, changes requested, behind its base), is no merge waiting any more, and the
            // card shows what GitHub shows rather than "merging when checks pass" for good (pilot #244).
            var merge = dropped is null && pr is not null ? await github.MergeStateAsync(flight.RepoPath, number, cancellationToken) : null;
            if (merge is not null && pr is not null && await LeftArmedAsync(flight, pr, merge, native, cancellationToken))
            {
                continue;
            }
            var checks = dropped is null ? await github.ChecksSummaryAsync(flight.RepoPath, number, cancellationToken) : null;
            if (checks is { IsUnread: true })
            {
                // GitHub did not say where the checks stand: the merge stays armed as it is, no line is built from the unread read, and the next look asks again.
                continue;
            }
            // Armed, but the merge queue threw it out: GitHub queues it again once the checks pass and throws it out again while
            // the cause stands, so "merging when checks pass" alone was a merge that never came (tianwen #1846, three times).
            // The rebase advice is for a conflict under a rebase merge only: one dropped for failed checks, by hand or with the
            // queue cleared is told only that it was.
            string Said(string line) => merge?.DroppedFromQueue is not { } thrownOut ? line
                : thrownOut.Contains("conflict", StringComparison.OrdinalIgnoreCase) && method.Equals("rebase", StringComparison.OrdinalIgnoreCase)
                    ? $"{line} Dropped from the merge queue: {thrownOut}. GitHub queues it again when the checks pass, and drops it again until the conflict is gone. A worker merges the base into the plane to resolve it; a merge queue that merges by rebase may still drop a branch brought up to date that way."
                    : $"{line} Dropped from the merge queue: {thrownOut}. GitHub queues it again when the checks pass.";
            if (dropped is null && merge is { AwaitsCheck: true } && checks?.Status != ChoiceStatus.Failing)
            {
                // Every check shown is green, but one GitHub requires is not there yet (a gate job starts once the builds finish):
                // the merge keeps waiting for it, and is neither taken nor dropped in that gap.
                legs?.ShowMerge(subject, Said(LegCommander.ArmedLine(checks, how, LegCommander.AwaitingCheckLine)), MergeWays.Armed);
                continue;
            }
            if (dropped is null && checks?.Status == ChoiceStatus.Pending)
            {
                // Said on the card as each check finishes.
                legs?.ShowMerge(subject, Said(LegCommander.ArmedLine(checks, how)), MergeWays.Armed);
                continue;
            }
            // The CI word: a head whose only red context is the node's own pilot/review status is not red CI (pilot #1897).
            var failed = checks?.Ci == ChoiceStatus.Failing;
            if (dropped is null && !failed && checks?.Status == ChoiceStatus.Failing)
            {
                // Only the pilot/review status is red: no CI failed, so nothing is sent back, run again or investigated, and the merge, which
                // stays strict about a red status, is not tried. It stays armed and waits for that status to clear (a new review or head).
                legs?.ShowMerge(subject, Said("waiting: the pilot/review status is red, the merge stays armed"), MergeWays.Armed);
                continue;
            }
            if (dropped is null && failed && legs is not null && await legs.OutsideReviewOnlyAsync(flight, number, head, cancellationToken))
            {
                // Only an outside review that never reached a model is red (pilot #1283): not a failure of the PR, so nothing is sent back,
                // run again or investigated, and no failure is counted. The red check still blocks the merge, which stays armed and is
                // looked at again; the Handled card says why, once, and the run is run again after its reset.
                legs.ShowMerge(subject, Said("waiting: the outside review is unavailable until its limit resets, the merge stays armed"), MergeWays.Armed);
                continue;
            }
            if (dropped is null && failed && legs is not null && await legs.NetworkRerunStepAsync(flight, number, head, cancellationToken) is { } networkStep)
            {
                // Only a network error in a setup step is red (pilot #1992): its run is run again once, nothing is sent back or investigated,
                // GitHub's auto-merge is left as it is and the merge stays armed, whoever armed it.
                legs.ShowMerge(subject, Said($"waiting: {checks?.FailedName ?? "a check"} failed on {LegCommander.NetworkWords(networkStep)}, the merge stays armed"), MergeWays.Armed);
                continue;
            }
            var checksFailed = dropped is null && failed;
            dropped ??= failed ? $"#{number}'s checks failed: the merge waited for them to pass" : null;
            if (native && dropped is null)
            {
                // GitHub merges it when its checks pass (and its other rules allow): the PR's MERGED, read above on a later look,
                // is what lands the flight.
                // A review GitHub still waits for is said: its merge is not "now".
                // Dropped from the queue once, its green checks mean GitHub queues it again, not that it merges now.
                legs?.ShowMerge(subject, Said(checks?.Status == ChoiceStatus.Passing
                    ? merge?.Reason is { } waits ? $"checks passed: GitHub waits for {waits} before it merges"
                        : merge?.DroppedFromQueue is not null ? "checks passed: GitHub queues it again" : "checks passed: GitHub merges it now"
                    : LegCommander.ArmedLine(checks, how)), MergeWays.Armed);
                continue;
            }
            // The node's own rerun of a failed check comes before anything is let go: the merge stays armed for it, GitHub's
            // auto-merge included, so a check that goes green on its second run merges as armed.
            var failedChecks = new FailureDecision(FailureAnswer.Unknown);
            if (checksFailed)
            {
                failedChecks = await InvestigateAsync(flight, number, head, FailureWhere.Ci, mergeGroup: false, cancellationToken);
            }
            // Held for an investigation: no rerun and no go-around, and the merge stays armed as it is.
            if (failedChecks.Held)
            {
                continue;
            }
            if (checksFailed && byRules && legs is not null && await RerunningAsync(flight, number, head, failedChecks, cancellationToken))
            {
                continue;
            }
            // GitHub's auto-merge would merge a head that moved, or one whose check was re-run green, on its own: off first.
            var autoMergeNote = "";
            if (native && pr is { State: "OPEN" })
            {
                try
                {
                    await github.DisarmAutoMergeAsync(flight.RepoPath, number, cancellationToken);
                    autoMergeNote = " GitHub's auto-merge is turned off.";
                }
                catch (FlightException ex)
                {
                    autoMergeNote = $" GitHub's auto-merge could not be turned off ({ex.Message}): switch it off on the PR page, or it merges once the checks pass.";
                }
            }
            if (checksFailed && byRules && legs is not null)
            {
                // The node armed this merge itself, so no person is waiting on a card for it: its failed checks send the leg
                // round, as a failing PR is sent back from its PR-ready card, not onto a For-you card the leg never reads.
                Disarm(flight);
                legs.DropMerge(flight.Code, $"#{number}'s checks failed on {CommitRefs.Short(head)}");
                if (_failed.Add($"{flight.Code} {head}") && await ChecksFailedOnceAsync(flight.Code, head, cancellationToken) is { } why)
                {
                    var failChoices = legs.ChecksFailedChoices(flight.Code, head, number);
                    state.RaiseCard(CardBin.Ring, "pr-checks-failed", subject, LegCommander.ChecksFailedTitle(flight.Code, number, checks?.FailedName, why), why + autoMergeNote, failChoices, link: pr?.Url,
                        summary: legs.ChecksFailedSummary(flight.Code, number, why, failChoices));
                }
                continue;
            }
            // Another merge of its repo holds the turn (a batch holds it through its CI): asked at a later look, as the merge stays armed,
            // rather than waited on here while every other PR goes unlooked at.
            if (dropped is null && legs is not null && legs.TurnHeld(flight.Repo))
            {
                continue;
            }
            var armed = state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.PrReady && c.Subject == subject && c.Choices.Any(ch => ch.Verb == Verbs.Merge && ch.Status == ChoiceStatus.Armed)).Select(c => c.Id).ToList();
            if (dropped is null && legs is not null)
            {
                // A passing refusal's backoff has not run out: the merge stays armed and is asked at the look after it.
                var armedKey = $"armed {flight.Code} {head}";
                if (_mergeTries.TryGetValue(armedKey, out var armedEarlier) && StillWaiting(armedEarlier))
                {
                    continue;
                }
                var result = await legs.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = subject, Args = [head, method], Who = "node" }, cancellationToken).ToEndAsync(cancellationToken);
                var refusal = MergeRefusals.Of(result);
                if (refusal is { Class: MergeRefusalClass.NodeWait })
                {
                    // The node's own wait: the merge stays armed and is asked again at a later look. Nothing is dropped and no card is raised (PIL864).
                    continue;
                }
                if (refusal is { Class: MergeRefusalClass.Passing })
                {
                    // A refusal that passes by itself (GitHub's 5xx, a busy queue, a branch the node brings up to date): asked again on the
                    // same backoff as the node's own merge, so a stuck merge is not unnoticed. The third failure lets the merge go and rings.
                    var tries = _mergeTries.TryGetValue(armedKey, out var armedBefore) ? new List<DateTimeOffset>(armedBefore.At) : new List<DateTimeOffset>();
                    tries.Add(time.GetUtcNow());
                    if (tries.Count < PassingTriesBeforeRing)
                    {
                        _mergeTries[armedKey] = new MergeTries(tries, NextTry(refusal, result, tries.Count), refusal.Action == MergeAction.WaitForRateLimit);
                        continue;
                    }
                    _mergeTries.Remove(armedKey);
                    Disarm(flight);
                    legs.DropMerge(flight.Code, $"#{number}'s merge was refused {tries.Count} times: {LegCommander.OneLine(result.Error ?? "no reason given")}");
                    RaiseMergeRefused(flight, new CardChoice { Label = "Merge the PR", Verb = Verbs.Merge, Target = subject, Args = [head, method] }, result, refusal, tries, armedKey, "armed");
                    continue;
                }
                _mergeTries.Remove(armedKey);
                dropped = result.Ok ? null : $"its checks passed, but the merge was refused: {result.Error}";
                if (result.Ok && result.Way is null)
                {
                    // Merged: its landing closed the card as landed; it says it merged.
                    foreach (var id in armed)
                    {
                        state.NoteOutcome(id, $"merged as #{number}, {flight.Code} landed", flight.PullRequestUrl);
                    }
                }
                else if (result.Ok && result.Way == MergeWays.Updated)
                {
                    // Behind its base: brought up to date and reviewed afresh, which offers the merge again; nothing was dropped.
                    state.RaiseCard(CardBin.Handled, CardKinds.NodeRan, subject, $"{flight.Code}'s PR #{number} was updated and is reviewed again", result.Made);
                    continue;
                }
                else if (result.Ok && result.Way == MergeWays.InProgress)
                {
                    // Another merge of this flight is already running: not merged yet, so the flight stays armed and the
                    // running merge reports its own result.
                    continue;
                }
                else if (result.Ok)
                {
                    // Joined the merge queue instead: the flight keeps flying, and its card says so (LegCommander.RunAsync).
                    continue;
                }
            }
            Disarm(flight);
            if (dropped is null)
            {
                continue;
            }
            legs?.DropMerge(flight.Code, failed && checks is { FailedName: { } failedName } ? $"check {failedName} failed on {CommitRefs.Short(head)}" : dropped);
            var headNow = LegCommander.HeadToMerge(flight, pr?.Head ?? head);
            var (title, detail, link) = failed && checks is { FailedName: { } name }
                ? ($"{flight.Code}'s PR #{number}: check {name} failed", $"The merge waited for the checks to pass, and {name} failed on {CommitRefs.Short(head)}. Redo the leg to fix it, re-run the checks, or merge again.{autoMergeNote}", checks.FailedLink)
                : ($"{flight.Code}'s merge did not go through: {(dropped.Split('\n')[0].Length > 70 ? dropped.Split('\n')[0][..67].TrimEnd() + "..." : dropped.Split('\n')[0])}", dropped + autoMergeNote, null);
            if (legs is null || !legs.ShowMergeFailed(flight.Code, headNow, method, title, detail, link ?? flight.PullRequestUrl, rerun: failed,
                    goAroundWhy: failed ? $"the PR's checks failed{(checks?.FailedName is { } n ? $" ({n})" : "")} on {CommitRefs.Short(head)}: read them (gh pr checks {number}, then gh run view <run> --log-failed; when gh pr checks meets GitHub's rate limit, over REST: gh api repos/{{owner}}/{{repo}}/commits/<head>/check-runs for each run's name, conclusion and html_url, then gh api repos/{{owner}}/{{repo}}/actions/jobs/<id>/logs for a failed job's log), make them pass on every runner, and push" : dropped,
                    because: failed ? (checks?.FailedName is { } failedCheck ? $"because check {failedCheck} failed" : "because the PR's checks failed") : $"({LegCommander.OneLine(dropped)})"))
            {
                state.CloseHeldCards(subject, MergeDropped);
                state.RaiseCard(CardBin.ForYou, MergeDropped, subject, $"{flight.Code}'s merge did not go through: {LegCommander.OneLine(dropped)}", dropped,
                    [new CardChoice { Label = $"Merge {flight.Code}'s PR again", Note = $"at {CommitRefs.Short(headNow)}", Verb = Verbs.Merge, Target = subject, Args = [headNow] }], link: flight.PullRequestUrl);
            }
        }
    }

    /// <summary>
    /// A merge armed on the flight whose PR GitHub no longer shows as waiting for it (<paramref name="merge"/> is anything but
    /// armed, checks running, or merged; a failed check is <see cref="MergeWhenGreenAsync"/>'s own path, and a node that polls also
    /// merges a ready one itself): the arm is cleared, GitHub's auto-merge turned off where an update is due, and the card says
    /// what GitHub says. Conflicts and behind are shown by the card loop, which merges the base in. True when the merge is no longer armed.
    /// </summary>
    private async Task<bool> LeftArmedAsync(FlightRow flight, PullRequest pr, MergeState merge, bool native, CancellationToken cancellationToken)
    {
        var left = merge.Kind switch
        {
            MergeKinds.Armed or MergeKinds.Pending or MergeKinds.Merged => false,
            MergeKinds.Ready or MergeKinds.RebaseOnly => native,
            MergeKinds.Blocked => merge.FailedName is null,
            _ => true,
        };
        if (!left)
        {
            return false;
        }
        // Whatever the card shows now, the merge it offered again is not one GitHub does by itself: its auto-merge is turned off for
        // every state the merge left (a ready one has none on it, a closed PR has nothing to turn off). Conflicts and behind move
        // the head next, and a changes-requested, draft or blocked PR on a repo without required reviews would still merge on green.
        if (native && merge.Kind is not (MergeKinds.Ready or MergeKinds.RebaseOnly or MergeKinds.Closed))
        {
            try
            {
                await github.DisarmAutoMergeAsync(flight.RepoPath, pr.Number, cancellationToken);
            }
            catch (FlightException ex)
            {
                // Still armed on GitHub, so still armed here: the next look turns it off again, and the node's update refuses meanwhile.
                await Error.WriteLineAsync($"pr checks: {flight.Code}'s auto-merge could not be turned off: {ex.Message}");
                if (legs is not null)
                {
                    legs.ShowMerge(Verbs.FlightTarget(flight.Code), $"GitHub shows the PR as {merge.Kind}, but its auto-merge could not be turned off ({ex.Message}): switch it off on the PR page, or it merges once the checks pass", MergeWays.Armed);
                }
                return true;
            }
        }
        Disarm(flight);
        var subject = Verbs.FlightTarget(flight.Code);
        // The arm is gone, so its entry leaves the queue too: a conflicting or behind PR is brought up to date by the card loop and
        // offered again, never merged from this entry.
        legs?.DropMerge(flight.Code, merge.Kind switch
        {
            MergeKinds.Ready or MergeKinds.RebaseOnly => "GitHub's auto-merge was turned off",
            MergeKinds.ChangesRequested => "a review asks for changes",
            MergeKinds.Blocked => $"GitHub blocks it: {merge.Reason}",
            MergeKinds.Conflicts => "it conflicts with its base: the base is merged in, and the merge offered again once that stands",
            MergeKinds.Behind => "it is behind its base: the base is merged in, and the merge offered again once that stands",
            _ => $"GitHub shows it as {merge.Kind}",
        });
        var offered = LegCommander.HeadToMerge(flight, pr.Head);
        if (legs is not null && ShowingMerge(subject) is { } card)
        {
            legs.ShowMergeState(card, merge, offered);
        }
        else if (merge.Kind is not (MergeKinds.Conflicts or MergeKinds.Behind))
        {
            // No card shows the merge to say it: a For-you card does, as for any dropped merge.
            var why = merge.Kind switch
            {
                MergeKinds.Ready or MergeKinds.RebaseOnly => "GitHub's auto-merge was turned off",
                MergeKinds.ChangesRequested => "a review asks for changes",
                MergeKinds.Blocked => $"GitHub blocks it: {merge.Reason}",
                _ => $"GitHub shows it as {merge.Kind}",
            };
            state.CloseHeldCards(subject, MergeDropped);
            state.RaiseCard(CardBin.ForYou, MergeDropped, subject, $"{flight.Code}'s merge did not go through: {LegCommander.OneLine(why)}", $"{why}. Merge again once that is dealt with.",
                [new CardChoice { Label = $"Merge {flight.Code}'s PR again", Note = $"at {CommitRefs.Short(offered)}", Verb = Verbs.Merge, Target = subject, Args = [offered] }], link: flight.PullRequestUrl);
        }
        return true;
    }

    // The open card that shows a flight's merge: its PR-ready card, or the one turned to what failed.
    private CardRow? ShowingMerge(string subject) =>
        state.Cards(openOnly: true).FirstOrDefault(c => c.Kind is LegCommander.PrReady or LegCommander.MergeFailed && c.Subject == subject && c.Choices.Any(ch => ch.Verb == Verbs.Merge));

    /// <summary>How long a hold the watchtower took circles before a card asks the person to merge as it is or wait.</summary>
    public TimeSpan HoldingBound { get; init; } = LegCommander.DefaultHoldingBound;

    /// <summary>Whether the watchtower is live now; null reads as live (a node built without one is not asked).</summary>
    public Func<bool>? WatchtowerLive { get; set; }

    // When the holding-timeout card of a hold (flight code and Holding.Since) was last raised: once per hold, again only a bound after a Wait.
    // In memory only; the store adds what a restart empties (#2075, #2076): the hold's latest holding-timeout card, counted from its close
    // (the Keep waiting answer) or from its At while open, so the wait runs a whole bound from the answer. A card the node closed itself (the hold
    // was moving, or ended) is no answer and counts for nothing.
    private readonly Dictionary<string, DateTimeOffset> _holdingRung = new(StringComparer.Ordinal);

    // The later of the in-memory ring time and the latest holding-timeout card of this hold in the store; null when neither knows one.
    private DateTimeOffset? WaitedFrom(string key, string subject, DateTimeOffset holdSince)
    {
        DateTimeOffset? latest = _holdingRung.TryGetValue(key, out var rung) ? rung : null;
        foreach (var c in state.CardsOf(LegCommander.HoldingTimeoutKind, subject))
        {
            if (c.At < holdSince || (c.State != CardState.Open && c.ClosedBy == "node"))
            {
                continue;
            }
            var at = c.State == CardState.Open ? c.At : c.ClosedAt ?? c.At;
            if (latest is not { } l || at > l)
            {
                latest = at;
            }
        }
        return latest;
    }

    // The last time a look saw the start gate hold a hold's own leg (same key as _holdingRung), so the bound counts from when the gate lets go (#2075).
    // In memory only: a restart empties it. A gate still holding is seen again at the next look; one that let go while the node was down is
    // covered by RestartGrace.
    private readonly Dictionary<string, DateTimeOffset> _gateHeldAt = new(StringComparer.Ordinal);

    // When these checks were built, which is the node's start.
    private readonly DateTimeOffset _startedAt = time.GetUtcNow();

    /// <summary>
    /// How long after the node's start a hold whose leg is Planned rings nothing: the gate may have let go while the node was down, and a look
    /// can come before the sweep that starts the leg (<see cref="FlightAdvance"/>: one at start, the next a minute on) (#2075).
    /// </summary>
    public TimeSpan RestartGrace { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A flight in a holding pattern holds while its review-notes leg makes the fixes. A hold no leg makes the fixes of is settled by the node
    /// (<see cref="LegCommander.SettleNodeHoldAsync"/>): it plans the leg, rings the owner, or releases a hold whose notes all have an end. A hold
    /// whose leg was planned and never started, or that nobody clears, rings once it is older than <see cref="HoldingBound"/>: a Ring card asks
    /// the person to merge as it is or wait. Closed when the hold ends. A flight on the owner's hold (#771) is left alone until it is released.
    /// A leg in line for admission is not neglect (#1437): no card rings for it, and the bound counts from its admission, from the flight's release from a wait on another flight (<see cref="FlightRow.ReleasedAt"/>), or from the end of the owner's hold (<see cref="FlightRow.OffHoldAt"/>, #1940).
    /// </summary>
    private async Task LookAtHoldsAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var cards = state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.HoldingTimeoutKind).ToList();
        var flights = state.Flights();
        var closedHere = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in cards)
        {
            var code = Verbs.FlightCodeOf(card.Subject);
            var held = flights.FirstOrDefault(f => f.Code == code);
            if (held is not { State: not FlightState.Landed, Holding: not null })
            {
                state.CloseCard(card.Id, "the hold ended", "node");
            }
            else if (card.At < held.Holding.Since)
            {
                // The card asked about an earlier hold; a verdict replaced it with a fresh one (#1468).
                state.CloseCard(card.Id, "a verdict replaced the hold this card asked about", "node");
                closedHere.Add(card.Id);
            }
        }
        cards.RemoveAll(c => closedHere.Contains(c.Id));
        // Drop a gate stamp whose flight no longer has that hold.
        var liveHolds = flights.Where(f => f.Holding is not null).Select(f => $"{f.Code} {f.Holding?.Since.UtcTicks}").ToHashSet(StringComparer.Ordinal);
        foreach (var stale in _gateHeldAt.Keys.Where(k => !liveHolds.Contains(k)).ToList())
        {
            _gateHeldAt.Remove(stale);
        }
        foreach (var flight in flights.Where(f => f is { State: not FlightState.Landed and not FlightState.Held, Holding: not null, PullRequest: not null, OnHold: null }))
        {
            if (flight.Holding is not { } holding)
            {
                continue;
            }
            var key = $"{flight.Code} {holding.Since.UtcTicks}";
            var subject = Verbs.FlightTarget(flight.Code);
            // What moves this hold now, and since when nothing has (#1437): a leg flying it or in line for admission, a review running, a
            // reviewer start out or queued by admission. A moving hold rings nothing, and an open card is closed as the node's.
            var (moving, since, holder) = HoldProgress(flight, holding, now);
            if (moving is not null)
            {
                foreach (var open in cards.Where(c => c.Subject == subject))
                {
                    state.CloseCard(open.Id, $"{flight.Code}'s hold is moving: {moving}", "node");
                }
                // A hold the node holds is still settled while it moves (its notes may all have an end, or its leg still wants planning):
                // moving only spares the ring below, never the node's own settling.
                if (holding.By is not { Length: > 0 } movingBy || movingBy == "node")
                {
                    if (legs is not null)
                    {
                        await legs.SettleNodeHoldAsync(flight.Code, holding.Since, cancellationToken);
                    }
                }
                continue;
            }
            if (holder is not null && now - since < HoldingBound)
            {
                continue;
            }
            // The first looks after a start leave a Planned leg to the sweep (see RestartGrace).
            if (holder is { State: LegState.Planned } && now - _startedAt < RestartGrace)
            {
                continue;
            }
            // A hold no leg makes the fixes of (By is the node) is the node's to settle: it plans the review-notes leg, rings the owner once
            // when it cannot, or releases the hold when every note has an end (pilot #1271: no watchtower grace, no taking of the hold).
            var legHeld = holding.By is { Length: > 0 } heldBy && heldBy != "node";
            if (!legHeld && legs is not null)
            {
                await legs.SettleNodeHoldAsync(flight.Code, holding.Since, cancellationToken);
                continue;
            }
            // The bound counts from when nothing last moved the hold. The head is the open PR-ready card's; a card the node closed for a leg wait (PIL1294) leaves
            // the reviewed head on the flight's review. A card a person dismissed rings nothing, as before.
            if (now - since < HoldingBound
                || cards.Any(c => c.Subject == subject)
                || (WaitedFrom(key, subject, holding.Since) is { } rung && now - rung < HoldingBound)
                || HoldingHead(subject, flight) is not { } head)
            {
                continue;
            }
            _holdingRung[key] = now;
            var why = holder is not null ? $"its {holder.Name} leg was planned and never started in {(int)HoldingBound.TotalMinutes} minutes"
                : $"nobody has cleared it in {(int)HoldingBound.TotalMinutes} minutes";
            var card = state.RaiseCard(CardBin.Ring, LegCommander.HoldingTimeoutKind, subject, $"{flight.Code}'s PR #{flight.PullRequest} is still on hold",
                $"{holding.Reason}. Merging lands the PR at the reviewed head, notes and all; waiting keeps it on hold and asks again in {(int)HoldingBound.TotalMinutes} minutes.",
                link: flight.PullRequestUrl,
                summary: $"{flight.Code} has been on hold for {(int)HoldingBound.TotalMinutes} minutes with nothing moving it, because {why}: merge it now with its notes, or hold off and be asked again.");
            state.UpdateChoices(card.Id,
            [
                new CardChoice { Label = "Clear the hold and merge", Verb = Verbs.Merge, Target = subject, Args = [head, legs?.Models.MergeMethod ?? "squash", LegCommander.MergeAsIs] },
                new CardChoice { Label = "Keep waiting", Verb = Verbs.Dismiss, Target = Verbs.CardTarget(card.Id), Args = ["waiting for the watchtower"] },
            ]);
        }
    }

    /// <summary>
    /// What moves a hold now, and since when nothing has. Moving (a reason, else null): the hold's leg is Flying or Planned and queued by admission,
    /// the flight's review is Reviewing, a reviewer start is out, the flight itself waits in admission, the leg is done and the fresh review waits for
    /// the 5-hour window or a slot, the CI budget stopped the flight's pushes, or an open review-notes cap card asks the owner (the last three, #1468). Quiet since the latest of the hold's start,
    /// the flight's last admission, its release from a wait on another flight (Held to Flying, <see cref="FlightRow.ReleasedAt"/>, #1940), the end of the owner's hold (<see cref="FlightRow.OffHoldAt"/>, #1940), the hold's leg's end and the review's end, so the leg's own flying and waiting is not counted. A Planned holder the start gate holds now also moves (#2075, asked read-only), and the bound counts from the last look that saw the gate hold it (in memory; after a restart a gate still holding is seen again at the next look, and one that let go has <see cref="RestartGrace"/> for the sweep to start the leg). The holder is the
    /// hold's leg while it is still Planned or Flying (the ring's why is then 'planned and never started').
    /// </summary>
    private (string? Moving, DateTimeOffset Since, LegRow? Holder) HoldProgress(FlightRow flight, FlightHolding holding, DateTimeOffset now)
    {
        var leg = holding.By is { Length: > 0 } by && by != "node" ? state.Legs(flight.Code).FirstOrDefault(l => l.Name == by) : null;
        var holder = leg is { State: LegState.Flying or LegState.Planned } ? leg : null;
        var since = holding.Since;
        var pause = legs?.GitHubPauseOf(flight.Code);
        // Asked read-only (#2075): a Planned holder the start gate holds now is waiting, not neglected; the bound counts from when the gate last held it.
        var gateKey = $"{flight.Code} {holding.Since.UtcTicks}";
        StartHeld? gateHeld = holder is { State: LegState.Planned } && legs is not null ? legs.StartGateHolds(flight, holder) : null;
        if (gateHeld is not null)
        {
            _gateHeldAt[gateKey] = now;
        }
        DateTimeOffset? gateSeen = _gateHeldAt.TryGetValue(gateKey, out var seen) ? seen : null;
        foreach (var at in new[] { flight.AdmittedAt, flight.ReleasedAt, flight.OffHoldAt, leg?.FinishedAt, flight.Review?.FinishedAt, pause, gateSeen })
        {
            if (at is { } t && t > since)
            {
                since = t;
            }
        }
        string? moving = holder switch
        {
            { State: LegState.Flying } => $"its {holder.Name} leg is flying",
            { State: LegState.Planned } when pause is { } until && now < until => $"its {holder.Name} leg waits for GitHub's pause to end",
            { State: LegState.Planned, Queued: { } queued } => $"its {holder.Name} leg is next, {AdmissionReasons.Short(queued)}",
            { State: LegState.Planned } when gateHeld is not null => $"its {holder.Name} leg waits for the start gate: {gateHeld.Say}",
            _ when flight.Review is { State: ReviewState.Reviewing } => "its review is running",
            _ when legs?.Starting(flight.Code) == true => "a start is out",
            _ when flight.Queued is { } waits => $"the flight waits in admission: {waits}",
            // The leg is done and the fresh review is due: the sweep's reviewer start waits on the 5-hour window or a slot (#1468).
            _ when flight.Review is null && flight.PullRequest is not null && state.Legs(flight.Code) is { Length: > 0 } all && all.All(l => l.State == LegState.Done)
                => "the fresh review waits to start (the 5-hour window or a slot holds the reviewer)",
            // The blocker is already an owner's card: the CI budget stop or the review-notes cap (#1468).
            _ when flight.Ci is { CappedWhy: { Length: > 0 } capped } => $"the CI stop holds its pushes and the owner is asked ({capped})",
            _ when state.CardsOf(LegCommander.ReviewNotesCapKind, Verbs.FlightTarget(flight.Code)).Any(c => c.State == CardState.Open)
                => "the review-notes cap card asks the owner",
            _ => null,
        };
        return (moving, since, holder);
    }

    /// <summary>
    /// The head a holding flight's timeout card merges: the open PR-ready card's Merge head, or, where the node itself closed that card
    /// for a leg wait (<see cref="LegCommander.LegWaitOutcome"/>), the flight's reviewed head. Null otherwise (no card, or one a person closed).
    /// </summary>
    private string? HoldingHead(string subject, FlightRow flight)
    {
        if (state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == LegCommander.PrReady && c.Subject == subject) is { } open)
        {
            return open.Choices.FirstOrDefault(c => c.Verb == Verbs.Merge) is { Args: [{ } cardHead, ..] } ? cardHead : null;
        }
        var latest = state.Cards(openOnly: false).Where(c => c.Kind == LegCommander.PrReady && c.Subject == subject).OrderByDescending(c => c.ClosedAt ?? c.At).FirstOrDefault();
        // A holding flight is given no PR-ready card (#1400): with none raised since the hold began, the reviewed head is what it merges.
        if (flight.Holding is { } hold && (latest is null || latest.At < hold.Since))
        {
            return flight.Review?.ReviewedHead;
        }
        return LegCommander.IsNodeWaitOutcome(latest?.Outcome) ? flight.Review?.ReviewedHead : null;
    }

    /// <summary>
    /// A flight whose review passed at its PR's head, every leg done, with no merge card open and none closed for that head, is
    /// given its PR-ready card (holding-aware): the node merges only from one, and a node that restarted between the stored
    /// verdict and the card left PIL682 flying for six hours (2026-11-03).
    /// </summary>
    private async Task RestorePassedWithoutCardAsync(CancellationToken cancellationToken)
    {
        if (legs is null)
        {
            return;
        }
        var carded = state.Cards(openOnly: true).Where(c => c.Kind is LegCommander.PrReady or LegCommander.MergeFailed).Select(c => c.Subject).ToHashSet(StringComparer.Ordinal);
        var waiting = new HashSet<string>(StringComparer.Ordinal);
        foreach (var flight in state.Flights().Where(f => f is { State: FlightState.Flying, PullRequest: not null, MergeWhenGreen: null, OnHold: null, Review: { State: ReviewState.Passed, ReviewedHead: not null } }
            && !carded.Contains(Verbs.FlightTarget(f.Code))))
        {
            var flown = state.Legs(flight.Code);
            if (flown.Length == 0 || flown.Any(l => l.State != LegState.Done) || legs.IsMerging(flight.Code))
            {
                continue;
            }
            waiting.Add(flight.Code);
            try
            {
                var pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
                if (pr is { State: "OPEN" } && flight.PullRequest is { } flightPr && pr.Number == flightPr && string.Equals(pr.Head, flight.Review?.ReviewedHead, StringComparison.OrdinalIgnoreCase))
                {
                    // A PR the merge queue holds, or let go unmerged, is LookAtQueuesAsync's (queued, or its drop handled): no new merge card.
                    var queue = await github.MergeQueueAsync(flight.RepoPath, flightPr, cancellationToken);
                    if (queue is { State: "OPEN" } && (queue.Queued
                        || (queue.RemovedAt is { } removed && !string.Equals(queue.RemovedReason, "merged", StringComparison.OrdinalIgnoreCase)
                            && !legs.RemovalPredatesHead(flight.Code, pr.Head, removed))))
                    {
                        // The queue answered, so the restore is no longer failing: a Ring card for it must not linger while the PR is queued (#1338).
                        _restoreFailing.Remove(flight.Code);
                        continue;
                    }
                    var stale = legs.StaleMergeAnswers(flight.Code, pr.Head);
                    if (await legs.RestorePrReadyAsync(flight.Code, pr.Head, cancellationToken) && stale.Count > 0)
                    {
                        await ForgetMergedButOpenAsync(flight, stale[^1], cancellationToken);
                    }
                }
                _restoreFailing.Remove(flight.Code);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Any failure is retried at the next look (the flight stays in this sweep), logged each time, and past the bound it rings (#1338).
                await Error.WriteLineAsync($"pr checks: {flight.Code}'s PR-ready card could not be restored: {ex.Message}");
                // The next look reads the PR itself, not the last batch.
                state.PrPolls.MarkDue(flight.RepoPath, flight.Branch);
                RingRestoreFailing(flight, ex.Message);
            }
        }
        // A flight that restored, or left the state (a card, a merge, a new head), has its failure forgotten and its card closed.
        foreach (var code in _restoreFailing.Keys.Where(c => !waiting.Contains(c)).ToList())
        {
            _restoreFailing.Remove(code);
        }
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == RestoreFailedKind && !(Verbs.FlightCodeOf(c.Subject) is { } failing && _restoreFailing.ContainsKey(failing))))
        {
            state.CloseCard(card.Id, "the PR-ready card was restored, or the flight left that state", "node");
        }
    }

    /// <summary>
    /// A PR-ready card was closed as an answered merge, yet GitHub shows the PR OPEN at that head, unqueued, past
    /// <see cref="LegCommander.MergedButOpenBound"/> (#1462): the card is raised again, and the node's memory of having asked (the keys of
    /// _autoMerged, _mergeTries and _refusedCards, and a merged merge entry of the head) is dropped so it asks again.
    /// </summary>
    private async Task ForgetMergedButOpenAsync(FlightRow flight, CardRow answered, CancellationToken cancellationToken)
    {
        var prefix = $"{flight.Code} ";
        foreach (var key in _autoMerged.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _autoMerged.Remove(key);
        }
        foreach (var key in _mergeTries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _mergeTries.Remove(key);
        }
        foreach (var key in _refusedCards.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _refusedCards.Remove(key);
        }
        if (state.Merges().FirstOrDefault(m => m.Flight == flight.Code) is { State: MergeEntryState.Merged })
        {
            state.RemoveMerge(flight.Code);
        }
        var said = $"{flight.Code}'s PR #{flight.PullRequest} was answered as merged ({answered.Outcome}) at {answered.ClosedAt?.ToLocalTime():HH:mm}, but GitHub still shows it open at head {(flight.Review?.ReviewedHead is { } reviewedHead ? CommitRefs.Short(reviewedHead) : "an unknown head")}";
        await Error.WriteLineAsync($"pr checks: {said}: its PR-ready card is raised again and the node asks for the merge again");
        state.RaiseCard(CardBin.Handled, CardKinds.NodeRan, Verbs.FlightTarget(flight.Code), $"{flight.Code}'s merge was answered but the PR is still open",
            $"{said}. No merge is under way, armed or queued, so the node raised the PR-ready card again and asks for the merge again.");
    }

    /// <summary>The Ring card kind for a passed flight whose PR-ready card has failed to restore for longer than <see cref="HoldingBound"/> (#1338).</summary>
    public const string RestoreFailedKind = "pr-ready-restore-failed";

    // When each flight's restore first failed (and was not since seen to work): the bound counts from it.
    private readonly Dictionary<string, DateTimeOffset> _restoreFailing = new(StringComparer.Ordinal);

    private void RingRestoreFailing(FlightRow flight, string why)
    {
        var now = time.GetUtcNow();
        if (!_restoreFailing.TryGetValue(flight.Code, out var since))
        {
            _restoreFailing[flight.Code] = since = now;
        }
        var subject = Verbs.FlightTarget(flight.Code);
        if (now - since < HoldingBound || state.Cards(openOnly: true).Any(c => c.Kind == RestoreFailedKind && c.Subject == subject))
        {
            return;
        }
        var card = state.RaiseCard(CardBin.Ring, RestoreFailedKind, subject, $"{flight.Code}'s PR-ready card could not be restored",
            $"{flight.Code}'s review passed and every leg is done, but the node could not raise its PR-ready card for {(int)HoldingBound.TotalMinutes} minutes: {why}. It tries again at every look and closes this card once it works.",
            link: flight.PullRequestUrl,
            summary: $"{flight.Code} passed its review but its PR-ready card could not be restored for {(int)HoldingBound.TotalMinutes} minutes ({why}); the node keeps trying.");
        // The person can land the PR at the head the passed review read without waiting for the card (as the holding timeout's card does).
        // A holding flight's merge is refused (the hold is the owner's to clear), so the button is not offered for it: only what can be used now.
        var keep = new CardChoice { Label = "Keep trying", Verb = Verbs.Dismiss, Target = Verbs.CardTarget(card.Id), Args = ["the node keeps trying to restore the card"] };
        state.UpdateChoices(card.Id, flight.Holding is not null || flight.Review?.ReviewedHead is not { } reviewedHead
            ? [keep]
            : [new CardChoice { Label = "Land at the reviewed head", Verb = Verbs.Merge, Target = subject, Args = [reviewedHead, legs?.Models.MergeMethod ?? "squash"] }, keep]);
    }

    /// <summary>
    /// PIL1283: the failed runs of <paramref name="runs"/> whose log says the outside review never reached a model, every failed job of the run
    /// (<see cref="CiRun.FailedJobs"/>, else the jobs its log names) a no-model review. Workflow by workflow, and from the runs alone, so the
    /// node's memory is not needed (it is empty after a restart):
    /// <list type="bullet">
    /// <item>a red workflow has the oldest and the newest run of its red streak read (<see cref="CiBudgets.RedStreak"/>): the oldest is the run
    /// its red clock counts from unless it never reached a model, and a findings run or one still going at the top cannot hide an earlier
    /// no-model streak;</item>
    /// <item>a workflow green now has its newest and oldest failed run read the same way;</item>
    /// <item>a workflow one of those reads, or the memory, shows to be a no-model review has every failed run of it read.</item>
    /// </list>
    /// So a workflow of real failures costs at most two reads, red or green now.
    /// Each read is once per run and <c>run_attempt</c>; one gh could not make counts the run as failed this time.
    /// </summary>
    private static async Task<HashSet<long>> NoModelRunsAsync(OutsideReviews reviews, FlightRow flight, CiRun[] runs, CancellationToken cancellationToken)
    {
        HashSet<long> noModel = [];
        foreach (var workflow in runs.GroupBy(r => r.Name))
        {
            var failed = workflow.Where(CiBudgets.Failed).ToList();
            if (failed.Count == 0)
            {
                continue;
            }
            var review = failed.Any(r => reviews.TryKnown(r.Id, r.Attempt, out var known) && known.Run(r.FailedJobs) is not null);
            if (!review && CiBudgets.RedStreak(workflow) is [var newest, ..] streak)
            {
                review = await NoModelAsync(streak[^1]) || (streak.Count > 1 && await NoModelAsync(newest));
            }
            else if (!review && CiBudgets.RedStreak(workflow).Count == 0)
            {
                // Green now: its earlier failed runs may be no-model reviews the memory lost in a restart. The newest and the oldest are read
                // (once per run and attempt); either one that never reached a model has every failed run of the workflow read.
                review = (failed.MaxBy(r => r.Id) is { } newestFailed && await NoModelAsync(newestFailed))
                    || (failed.Count > 1 && failed.MinBy(r => r.Id) is { } oldestFailed && await NoModelAsync(oldestFailed));
            }
            if (!review)
            {
                continue;
            }
            foreach (var run in failed)
            {
                if (await NoModelAsync(run))
                {
                    noModel.Add(run.Id);
                }
            }
        }
        return noModel;

        async Task<bool> NoModelAsync(CiRun run) =>
            await reviews.AskRunAsync(flight.RepoPath, run.Id, run.Attempt, run.FailedJobs, cancellationToken) is { Known: true, NoModel: not null };
    }

    /// <summary>PIL987: git, to read a workflow file at a flight's head and at its base (the self-made trigger stop). Null for one built without: that stop is then not judged.</summary>
    public IGit? Git { get; set; }

    // PIL987: each red run's failures, read once per run and attempt (and only once a streak has N runs), kept in memory as the no-model answers are
    // and dropped when the run is no longer on its flight's branch. A read that failed is not kept: the next count asks again.
    private readonly Dictionary<(string Code, long Run, int Attempt), IReadOnlySet<string>> _runFailures = [];

    // PIL987: whether a run's workflow file triggered on the flight's own push (decided once, when the run is first seen), by flight code and run id.
    private readonly Dictionary<(string Code, long Run), bool> _selfMade = [];

    /// <summary>
    /// PIL987: the no-progress stop of a flight's CI. Per workflow, its counted red runs (<see cref="CiBudgets.CountedRedRuns"/>) are read for their
    /// failures only once there are N of them, newest first until N runs with known failures are had (<see cref="RunFailuresAsync"/>), then judged by
    /// <see cref="CiBudgets.NoProgress"/>. Null while no workflow shows no progress.
    /// </summary>
    private async Task<string?> NoProgressAsync(FlightRow flight, CiRun[] runs, IReadOnlySet<long> noModel, int n, CancellationToken cancellationToken)
    {
        var since = flight.Ci?.RedAcknowledgedAt;
        foreach (var workflow in runs.GroupBy(r => r.Name))
        {
            var red = CiBudgets.CountedRedRuns(workflow, noModel, since);
            if (red.Count < n)
            {
                continue;
            }
            Dictionary<long, IReadOnlySet<string>> failures = [];
            foreach (var run in red)
            {
                if (await RunFailuresAsync(flight, run, cancellationToken) is { Count: > 0 } known)
                {
                    failures[run.Id] = known;
                    if (failures.Count == n)
                    {
                        break;
                    }
                }
            }
            if (CiBudgets.NoProgress(red, n, failures) is { } stop)
            {
                return CiBudgets.NoProgressWhy(stop);
            }
        }
        // Runs that left the branch's list take their failures with them.
        foreach (var key in _runFailures.Keys.Where(k => k.Code == flight.Code && !runs.Any(r => r.Id == k.Run && r.Attempt == k.Attempt)).ToList())
        {
            _runFailures.Remove(key);
        }
        return null;
    }

    /// <summary>
    /// A red run's failures: its failing test names from its log, else its compiler errors, else its failed job names. Empty when the log could not be read
    /// and the run names no failed job; kept in memory per run and attempt only when the log was read.
    /// </summary>
    private async Task<IReadOnlySet<string>> RunFailuresAsync(FlightRow flight, CiRun run, CancellationToken cancellationToken)
    {
        if (_runFailures.TryGetValue((flight.Code, run.Id, run.Attempt), out var kept))
        {
            return kept;
        }
        string? log;
        try
        {
            log = await github.RunFailedLogAsync(flight.RepoPath, run.Id, cancellationToken);
        }
        catch (Exception ex) when (ex is FlightException or System.ComponentModel.Win32Exception or IOException)
        {
            log = null;
        }
        if (log is null)
        {
            // A log that could not be read says nothing of what failed: no known failures, and asked again at the next count.
            return new HashSet<string>(StringComparer.Ordinal);
        }
        IEnumerable<string> names = [.. FailureSignature.Tests(log).Select(t => FailureSignature.NameOf(t.Test))];
        if (!names.Any())
        {
            names = FailureSignature.BuildErrors(log);
        }
        if (!names.Any())
        {
            names = run.FailedJobs ?? [];
        }
        IReadOnlySet<string> failures = new HashSet<string>(names, StringComparer.Ordinal);
        _runFailures[(flight.Code, run.Id, run.Attempt)] = failures;
        return failures;
    }

    /// <summary>
    /// PIL987: the self-made trigger stop: a run on the flight's branch from a workflow file that triggers on <c>pull_request</c> or <c>push</c> for the
    /// branch at the flight's head while the file at its base is absent or has no such trigger (<see cref="CiBudgets.TriggersOnItsOwnPush"/>). Decided once
    /// per run, when it is first seen; a run from before the owner's last <c>continue</c> does not count, and neither does a run of a file the owner allowed
    /// with it (<see cref="FlightCi.TriggersAllowed"/>), so the next push after the answer does not stop the flight again. The why and the files that
    /// stop it; a null why without git or a workflow path.
    /// </summary>
    private async Task<(string? Why, string[] Paths)> SelfMadeTriggerAsync(FlightRow flight, CiRun[] runs, CancellationToken cancellationToken)
    {
        if (Git is null)
        {
            return (null, []);
        }
        var since = flight.Ci?.RedAcknowledgedAt;
        var allowed = new HashSet<string>(flight.Ci?.TriggersAllowed ?? [], StringComparer.Ordinal);
        Dictionary<string, bool> byPath = new(StringComparer.Ordinal);
        string? why = null;
        var paths = new List<string>();
        foreach (var run in runs.OrderByDescending(r => r.Id))
        {
            if (run.WorkflowPath is not { Length: > 0 } path || run.Event is not ("push" or "pull_request"))
            {
                continue;
            }
            if (!_selfMade.TryGetValue((flight.Code, run.Id), out var made))
            {
                if (!byPath.TryGetValue(path, out made))
                {
                    var head = await FileAtAsync(flight.RepoPath, flight.Branch, path, cancellationToken);
                    var baseText = head.Known ? await FileAtAsync(flight.RepoPath, $"origin/{flight.Base}", path, cancellationToken) : head;
                    if (!baseText.Known)
                    {
                        baseText = await FileAtAsync(flight.RepoPath, flight.Base, path, cancellationToken);
                    }
                    if (!head.Known || !baseText.Known)
                    {
                        // Git could not say: not judged now, asked again at the next count.
                        continue;
                    }
                    made = CiBudgets.TriggersOnItsOwnPush(flight.Branch, flight.Base, head.Text, baseText.Text);
                    byPath[path] = made;
                }
                _selfMade[(flight.Code, run.Id)] = made;
            }
            if (made && !allowed.Contains(path) && (since is not { } ack || (run.CompletedAt ?? run.StartedAt) > ack))
            {
                if (!paths.Contains(path))
                {
                    paths.Add(path);
                }
                why ??= $"run {run.Id} came from {path}, a workflow whose pull_request or push trigger this flight's own diff added (the file at {flight.Base} has none for {flight.Branch}), so each of its pushes starts it";
            }
        }
        foreach (var key in _selfMade.Keys.Where(k => k.Code == flight.Code && !runs.Any(r => r.Id == k.Run)).ToList())
        {
            _selfMade.Remove(key);
        }
        return (why, [.. paths]);
    }

    // A file's text at a ref: Known when the ref exists (the text is null for a file it lacks), not Known when git could not say.
    private async Task<(bool Known, string? Text)> FileAtAsync(string repoPath, string reference, string path, CancellationToken cancellationToken)
    {
        if (Git is not { } git)
        {
            return (false, null);
        }
        var shown = await git.RunAsync(["show", $"{reference}:{path}"], repoPath, cancellationToken);
        if (shown.Ok)
        {
            return (true, shown.Output);
        }
        var known = await git.RunAsync(["rev-parse", "--verify", "--quiet", $"{reference}^{{commit}}"], repoPath, cancellationToken);
        return known.Ok ? (true, null) : (false, null);
    }

    /// <summary>How often a flight's CI spend is counted: each count reads the runs of its branch and the jobs of each run still going.</summary>
    public TimeSpan CiInterval { get; init; } = TimeSpan.FromMinutes(2);

    // When each flight's CI was last counted, so a look every 30 s does not read the Actions API every time.
    private readonly Dictionary<string, DateTimeOffset> _ciCounted = new(StringComparer.Ordinal);

    /// <summary>
    /// PIL795: counts each flying flight's PR's CI from GitHub Actions (<see cref="CiBudgets"/>) and puts it on the flight. PIL987: with
    /// no progress (the last <c>flight-ci-red-runs</c> finished runs of a workflow red with the same failures), red for more than three hours,
    /// or a run from a workflow the flight's own push made trigger, the flight is capped: its pushes are refused with the reason, and one
    /// For-you card rings the owner with continue, land what is green, or split. The card is raised once for a cap; the owner's
    /// <c>continue</c> lifts it and the streak counts afresh from then, and a cause that is gone lifts it by itself. PIL1023: the red
    /// bound does not run while the flight waits on a person and restarts when that wait ends (<see cref="CiBudgets.WaitOnPerson"/>); PIL1321: a wait
    /// for admission in the queue counts the same (<see cref="CiBudgets.WaitInQueue"/>); a cap
    /// already set stays until answered, only a new red cap is held back. The count writes only the flight's CI, on the row as it is by then:
    /// a review started while GitHub was read stays, a flight that landed or let its PR go is left alone, and an answer the owner gave
    /// is kept, with only the numbers moved and no card raised or closed.
    /// </summary>
    internal async Task LookAtCiAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var redRuns = legs?.Models.FlightCiRedRuns ?? NodeSettings.DefaultFlightCiRedRuns;
        foreach (var flight in state.Flights().Where(f => f is { State: FlightState.Flying, PullRequest: not null }))
        {
            if (_ciCounted.TryGetValue(flight.Code, out var last) && now - last < CiInterval)
            {
                continue;
            }
            // Poll by state (pilot #1293): a PR this look did not read from GitHub and the schedule does not have due is not asked for its runs
            // either. An earlier phase of the look that read the repo has already moved the PR's next-read time on, so "read fresh this look"
            // counts as due; a flight with a ready card read only later, in the card loop, is still due here.
            if (LookSnapshot.Current is { } look && _ciCounted.ContainsKey(flight.Code) && !look.ReadFresh(flight.RepoPath)
                && !state.PrPolls.Due(flight.RepoPath, [flight.Branch]))
            {
                continue;
            }
            CiRun[] runs;
            try
            {
                runs = await github.CiRunsAsync(flight.RepoPath, flight.Branch, cancellationToken);
            }
            catch (FlightException ex)
            {
                // One flight's runs GitHub would not list are not a reason to skip the others'; asked again at the next count.
                await Error.WriteLineAsync($"pr checks: {flight.Code}'s CI runs could not be read: {ex.Message}");
                continue;
            }
            _ciCounted[flight.Code] = now;
            // A PR let go (or swapped) while its runs were read: they are not the flight's any more.
            if (state.Flights().FirstOrDefault(f => f.Code == flight.Code) is not { State: FlightState.Flying } current
                || current.PullRequest != flight.PullRequest)
            {
                continue;
            }
            // PIL1283: a failed run whose log says the outside review never reached a model is neither failed nor red.
            HashSet<long> noModel = legs is null ? [] : await NoModelRunsAsync(legs.OutsideReviews, current, runs, cancellationToken);
            var counted = CiBudgets.Count(runs, current.Ci, now, noModel);
            // PIL1023: a flight waiting on a person (a review loop card, another card for the owner) does not run its red clock.
            // A cap already set is judged as before: only a new red cap is held back, so a card opening later never lifts a stop nobody answered.
            // PIL1321: so does a flight queued for admission (its repo held, the Opus cap), which could not fly to fix anything.
            var wait = counted.CappedWhy is null
                ? CiBudgets.Combine(CiBudgets.WaitOnPerson(state.Cards(), flight.Code, counted.RedSince), CiBudgets.WaitInQueue(current, state.Legs(flight.Code), counted.RedSince))
                : default;
            // PIL987: the loop guard is "no progress", not runner-hours: N red runs in a row with the same failures, red for hours, or a self-made trigger.
            var why = CiBudgets.Why(counted, now, wait)
                ?? await NoProgressAsync(current, runs, noModel, redRuns, cancellationToken);
            string[]? triggers = null;
            if (why is null)
            {
                (why, var paths) = await SelfMadeTriggerAsync(current, runs, cancellationToken);
                triggers = why is null ? null : paths;
            }
            var subject = Verbs.FlightTarget(flight.Code);
            if (why is not null && counted.CappedWhy is null)
            {
                counted = counted with { CappedWhy = why, CappedAt = now, Answer = null, TriggersStopped = triggers };
                // No card for a cap that was not stored.
                if (!WriteCount(counted))
                {
                    continue;
                }
                state.CloseCardsAbout(subject, "the CI cap was set again", CiBudgets.CapKind);
                state.RaiseCard(CardBin.ForYou, CiBudgets.CapKind, subject, $"{flight.Code}: CI stopped, {CiBudgets.Numbers(counted)}",
                    $"{flight.Code}: {why}. Nothing more is pushed for this flight until you answer: allow it to continue, or have the controller merge only its passing legs, or break it into smaller flights. {CiBudgets.DismissKeepsStop(flight.Code)}",
                    [
                        new CardChoice { Label = "Let it go on", Verb = Verbs.CiBudget, Target = subject, Args = [Verbs.CiContinue] },
                        new CardChoice { Label = "Land the green legs", Verb = Verbs.CiBudget, Target = subject, Args = [Verbs.CiLandGreen] },
                        new CardChoice { Label = "Break it up", Verb = Verbs.CiBudget, Target = subject, Args = [Verbs.CiSplit] },
                    ], link: flight.PullRequestUrl,
                    summary: $"The CI of {flight.Code} (PR {flight.PullRequestUrl}) is stopped: {why}. Pushes are stopped for it; you choose between letting it go on, landing only the passing legs, or breaking the flight up.");
                continue;
            }
            var lifted = why is null && counted.CappedWhy is not null;
            if (lifted)
            {
                // The cause is gone (a stop a previous version set for runner-hours alone, or a streak that moved on): the stop and its card go.
                counted = counted with { CappedWhy = null, CappedAt = null, Answer = null, TriggersStopped = null };
            }
            else if (why is not null)
            {
                // Capped already: the numbers move on, the stop and its card stay as they were raised.
                counted = counted with { CappedWhy = why, TriggersStopped = triggers };
            }
            if (WriteCount(counted) && lifted)
            {
                state.CloseCardsAbout(subject, "the flight's CI is no longer stopped", CiBudgets.CapKind);
            }

            // Puts the count on the row as it is by now, since GitHub was read off the command lock (#2215). True when this look's
            // judgement of the stop is what was stored, so its card may follow.
            bool WriteCount(FlightCi judged)
            {
                var stored = false;
                state.UpdateFlight(flight.Code, f =>
                {
                    if (f.State != FlightState.Flying || f.PullRequest != current.PullRequest)
                    {
                        return null;
                    }
                    // Another Ci than the one read holds the owner's answer: it stays, only the numbers move, and the next count judges the stop.
                    var asRead = f.Ci == current.Ci;
                    var next = asRead ? judged : CiBudgets.Count(runs, f.Ci, now, noModel);
                    // Written only when a number moved, so a look that finds the same spend does not stir every client's snapshot.
                    if (f.Ci is { } before && next with { CountedAt = before.CountedAt } == before)
                    {
                        return null;
                    }
                    stored = asRead;
                    return f with { Ci = next };
                });
                return stored;
            }
        }
    }

    // The branches of a repo whose PR the node reads: the flights flying with a PR and not on hold. A held flight (waiting on a connected flight) reads nothing.
    private string[] BranchesOf(string repoPath) =>
        [.. state.Flights().Where(f => f is { State: FlightState.Flying, PullRequest: not null, OnHold: null } && string.Equals(f.RepoPath, repoPath, StringComparison.OrdinalIgnoreCase)).Select(f => f.Branch)];

    /// <summary>One look at every open PR-ready card's PR.</summary>
    public async Task LookAsync(CancellationToken cancellationToken)
    {
        // One read per repo for the whole look (pilot #1293): the flights' PR, merge state, checks and queue reads below are answered from it.
        // Each PR has its own next-read time (state.PrPolls): a repo none of whose flights' PRs is due is not read, its PRs answered from its last read.
        using var snapshot = LookSnapshot.Begin(state.PrPolls, BranchesOf);
        // The flights with an armed merge as the look begins: their failed checks are the armed merge's to answer, even once it is dropped below.
        var armedAtStart = state.Flights().Where(f => f.MergeWhenGreen is not null).Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
        await RestorePassedWithoutCardAsync(cancellationToken);
        await LookAtHoldsAsync(cancellationToken);
        // A failure's investigation that is over (landed or withdrawn) lets the flights held for it go: re-queued, rerun, or their leg check run again.
        if (Alerts is { } alerts)
        {
            await alerts.ReleaseLandedAsync(cancellationToken);
        }
        await MergeWhenGreenAsync(cancellationToken);
        if (legs is not null)
        {
            await legs.LookAtMergesAsync(cancellationToken);
        }
        await LandMergedWithoutCardAsync(cancellationToken);
        await LookAtQueuesAsync(cancellationToken);
        await CancelLeftQueueRunsAsync(cancellationToken);
        if (legs is not null)
        {
            // What GitHub refused of a review's marks is set again at each look.
            await legs.RetryMarksAsync(cancellationToken);
        }
        await LookAtMarksAsync(cancellationToken);
        await SendRedCiRoundsAsync(armedAtStart, cancellationToken);
        await LookAtCiAsync(cancellationToken);
        if (legs?.CiChecks is { } ciChecks)
        {
            // PIL987: a CI check row whose flight landed, was withdrawn or whose finish ended without its loop ends, and its run is cancelled.
            await ciChecks.EndOrphansAsync(cancellationToken);
        }
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind is LegCommander.PrReady or LegCommander.MergeFailed))
        {
            var code = Verbs.FlightCodeOf(card.Subject);
            // A flight that landed (here, or on the node it moved to) has nothing to merge: its merge card closes, as a landing here does.
            if (state.Flights().FirstOrDefault(f => f.Code == code) is { State: FlightState.Landed })
            {
                state.CloseCard(card.Id, $"{code} landed", "node");
                continue;
            }
            if (state.Flights().FirstOrDefault(f => f.Code == code) is not { PullRequest: { } number } flight)
            {
                continue;
            }
            // An armed merge is MergeWhenGreenAsync's: GitHub is read there, and what it says is put on the card there.
            if (flight.MergeWhenGreen is not null)
            {
                continue;
            }
            // A flight waiting on a connected flight reads nothing (pilot #1293): not its PR, its issue fields nor its labels.
            if (flight.State == FlightState.Held)
            {
                continue;
            }
            // A merge command under way (waiting its turn, or for checks) says what it does on the card: the look leaves it be.
            if (legs is not null && legs.IsMerging(flight.Code))
            {
                continue;
            }
            var pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
            HandOver(flight, pr);
            if (pr is not null && pr.Number == number && pr.State is "MERGED" or "CLOSED")
            {
                var merged = pr.State == "MERGED";
                if (merged)
                {
                    // Merged reads on the card for the few seconds before it goes.
                    state.MarkMerged(card.Subject);
                }
                var outcome = merged ? $"merged on GitHub as #{number}" : $"#{number} closed on GitHub without a merge";
                state.CloseCard(card.Id, outcome, "github");
                // The node's refused merge of this PR has nothing left to offer.
                state.CloseCardsAbout(card.Subject, outcome, NodeMergeRefused);
                if (merged && flights is not null)
                {
                    try
                    {
                        await flights.LandAfterMergeAsync(flight.Code, pr.Head, cancellationToken);
                    }
                    catch (AlreadyLandingException)
                    {
                        // The landing under way lands the flight, or leaves it flying for the next look (pilot #1055).
                        continue;
                    }
                    catch (FlightException ex)
                    {
                        if (MergedUnder(flight.Code))
                        {
                            continue;
                        }
                        // Merged, but something of the flight's would be left behind: said on a ring, never left in a log.
                        RaiseNotLanded(flight, number, pr.Head, ex);
                    }
                }
                continue;
            }
            // The owner's hold (#771): the node takes no step for the flight, whatever its card offers, until it is released.
            if (flight.OnHold is not null)
            {
                continue;
            }
            // What GitHub says of the PR's merge, which the card's Merge mirrors; null while GitHub works it out.
            var merge = await github.MergeStateAsync(flight.RepoPath, number, cancellationToken);
            var head = LegCommander.HeadToMerge(flight, (pr?.Number == number ? pr.Head : null) ?? card.Choices.FirstOrDefault(c => c.Verb == Verbs.Merge)?.Args.FirstOrDefault() ?? "");
            if (card.Kind == LegCommander.MergeFailed)
            {
                // A failed check is said until GitHub says otherwise: re-run green on the PR page, or the PR made ready again, turns the
                // card back to a Merge; the go-around and re-run it offered stay while it is blocked. A card that says something
                // GitHub shows no state for (the head moved, a merge refused) stays until it is answered.
                if (card.Choices.Any(c => c.Verb == Verbs.RerunChecks)
                    && merge is { Kind: MergeKinds.Pending or MergeKinds.Ready or MergeKinds.RebaseOnly or MergeKinds.Armed or MergeKinds.Queued } && legs is not null)
                {
                    legs.ShowMergeState(card, merge, head, replaceWords: true);
                }
                continue;
            }
            // Reviewed and passed, but no longer merging into its base: main moved. The base is merged in by itself, once a head, and
            // it is reviewed afresh; a merge that conflicts is put to a worker. Nobody is asked anything meanwhile.
            var conflicts = pr is { Mergeable: "CONFLICTING" } && pr.Number == number || merge is { Kind: MergeKinds.Conflicts };
            if (conflicts || merge is { Kind: MergeKinds.Behind })
            {
                if (legs is not null && _rebased.Add($"{flight.Code} {head}")
                    && await legs.BringUpToDateAsync(flight.Code, cancellationToken) is { } why)
                {
                    await HandConflictOverInSweepAsync(flight.Code, why, cancellationToken);
                }
                // The node's own work, said to no one (PIL846, owner 2026-11-09: "I THOUGHT WE TAUGHT THIS SYSTEM NOT TO BOTHER ME ABOUT
                // REBASES"): the base is merged in, or the conflict is with a worker, and the fresh review after its push raises a new ready
                // card. The ready card, whose Merge GitHub would refuse now, is closed as handled, never turned into a ring.
                if (state.Cards(openOnly: true).Any(c => c.Id == card.Id))
                {
                    var what = conflicts ? "conflicts with its base" : "is behind its base";
                    state.CloseCard(card.Id, $"handled: the PR {what}; the node brings it up to date (a conflict goes to a worker) and a fresh review follows", "node");
                }
                continue;
            }
            // One read for both words: status counts the pilot/review status as a check (the card and the merge stay strict about it),
            // ci leaves it out, and only ci says the leg's work is red (pilot #1897).
            var summary = await github.ChecksSummaryAsync(flight.RepoPath, number, cancellationToken);
            var status = summary?.Status;
            var ci = summary?.Ci;
            if (status == ChecksSummary.UnreadStatus)
            {
                // GitHub did not answer the checks: the node's own wait for this look (#1429). Nothing is asked of GitHub, no card choice
                // is written with the unread word, no decision is made, nothing rings and the head is not marked as tried; the next look reads again.
                continue;
            }
            var showsArmed = card.Choices.Any(c => c.Verb == Verbs.Merge && c.Status is ChoiceStatus.Armed or ChoiceStatus.Queued);
            // Said on the card as GitHub has it, before anything is done about it: queued at its place, checks n of m, blocked on
            // which check, changes requested, ready.
            if (merge is not null && legs is not null)
            {
                // Read again after the awaits above, as below: the card's choices as they are now, not as they were.
                if (state.Cards(openOnly: true).FirstOrDefault(c => c.Id == card.Id) is { } current)
                {
                    legs.ShowMergeState(current, merge, head);
                }
            }
            else if (showsArmed)
            {
                // Said armed, but the node holds no armed merge and GitHub did not say more: the card offers the merge again.
                state.UpdateCard(card.Id, $"{flight.Code}'s PR #{number} is ready to merge", "Its merge is not armed any more: it left the merge queue unmerged, or was dropped. Merge arms it again.",
                    [.. card.Choices.Select(c => c.Verb == Verbs.Merge ? c with { Status = status, Note = null } : c)], card.Link,
                    summary: $"The merge of {flight.Code} is not armed any more; it left the merge queue unmerged, or was dropped. Merge arms it again.");
                continue;
            }
            // Reviewed and passed, but its checks failed: run again once, then sent back as changes, once a head, so the leg goes around.
            var reviewedFailure = new FailureDecision(FailureAnswer.Unknown);
            if (legs is not null && ci == ChoiceStatus.Failing && pr is { Number: var noModelNumber, Head: var noModelHead } && noModelNumber == number
                && await legs.OutsideReviewOnlyAsync(flight, number, CommitRefs.Short(noModelHead), cancellationToken))
            {
                // Only an outside review that never reached a model is red (pilot #1283): the card stays as it is, nothing is sent back.
                continue;
            }
            if (legs is not null && ci == ChoiceStatus.Failing && pr is { Number: var networkNumber, Head: var networkHead } && networkNumber == number
                && await legs.NetworkRerunAsync(flight, number, CommitRefs.Short(networkHead), cancellationToken))
            {
                // A network error in a setup step is run again once, never sent round or investigated (pilot #1992).
                continue;
            }
            if (ci == ChoiceStatus.Failing && pr is { Number: var seenNumber, Head: var seenHead } && seenNumber == number)
            {
                reviewedFailure = await InvestigateAsync(flight, number, seenHead, FailureWhere.Ci, mergeGroup: false, cancellationToken);
            }
            // Held for an investigation: its leg is not sent round and its checks are not run again until that is over.
            if (reviewedFailure.Held)
            {
                continue;
            }
            if (legs is not null && ci == ChoiceStatus.Failing && pr is { Number: var rerunNumber, Head: var rerunHead } && rerunNumber == number
                && await RerunningAsync(flight, number, rerunHead, reviewedFailure, cancellationToken))
            {
                continue;
            }
            if (legs is not null && ci == ChoiceStatus.Failing && pr is { } failed && failed.Number == number && _failed.Add($"{flight.Code} {failed.Head}"))
            {
                if (await ChecksFailedOnceAsync(flight.Code, failed.Head, cancellationToken) is { } why)
                {
                    var failChoices = legs.ChecksFailedChoices(flight.Code, failed.Head, number);
                    var failedCheck = summary?.FailedName;
                    state.RaiseCard(CardBin.Ring, "pr-checks-failed", Verbs.FlightTarget(flight.Code), LegCommander.ChecksFailedTitle(flight.Code, number, failedCheck, why), why, failChoices, link: failed.Url,
                        summary: legs.ChecksFailedSummary(flight.Code, number, why, failChoices));
                }
                continue;
            }
            if (merge is null || legs is null)
            {
                // Read again after the awaits above: a Merge pressed meanwhile armed or queued it, and writing the choices read
                // before that back with the checks' status turned "armed" into "pending" (MergeArmTests, flaky in CI). Merged too:
                // a merge done between its stamp and the card's closing read "passing" again (MergeMirrorTests, flaky in CI, #434).
                if (state.Cards(openOnly: true).FirstOrDefault(c => c.Id == card.Id) is not { } current
                    || current.Choices.Any(c => c.Verb == Verbs.Merge && c.Status is ChoiceStatus.Armed or ChoiceStatus.Queued or ChoiceStatus.Merged)
                    || state.Flights().FirstOrDefault(f => f.Code == flight.Code)?.MergeWhenGreen is not null)
                {
                    continue;
                }
                // A leg still to fly keeps the card's leg wait (its Merge a mark), whatever GitHub could not say: GitHub gives no merge state
                // right after a push (UNKNOWN), which is when a review-notes leg has just pushed, and writing the checks' status here
                // turned the Merge back into a button the node refuses (review of #924).
                if (legs is not null && legs.ShowLegWait(current))
                {
                    continue;
                }
                var choices = current.Choices.Select(c => c.Verb == Verbs.Merge ? c with { Status = status } : c).ToList();
                state.UpdateChoices(current.Id, choices, ifStill: current.Choices);
            }
            // A merge GitHub already holds (armed, or in its queue) is not asked for again.
            if (merge is not { Kind: MergeKinds.Armed or MergeKinds.Queued })
            {
                await MergePassedFlightAsync(card, flight, status, cancellationToken);
            }
        }
    }

    /// <summary>The card a merge the node asked for and GitHub or the node refused: why, with Merge to try again.</summary>
    public const string NodeMergeRefused = "autopilot-merge-refused";

    /// <summary>
    /// A flight whose review passed is merged by the node itself, from its PR-ready card, once its checks
    /// are not failing: green, or still running, when the merge waits for them (<see cref="FlightRow.MergeWhenGreen"/>). It
    /// once waited for an assistant to merge, and the watchtower may never merge, so the night's passed PRs sat for seven hours
    /// until the person pressed Merge (SE1, 2026-10-26). A refusal is acted on by its
    /// class (PIL864): the node's own wait is no card and the head is asked again once it ends; a refusal that passes by itself is
    /// asked again on <see cref="PassingBackoff"/> and rings only at the <see cref="PassingTriesBeforeRing"/>th failure; only a
    /// person's refusal rings at once, naming what failed, what was tried and the one thing to do.
    /// </summary>
    private async Task MergePassedFlightAsync(CardRow card, FlightRow flight, string? status, CancellationToken cancellationToken)
    {
        if (legs is null || status is ChoiceStatus.Failing or ChoiceStatus.Conflicting or ChecksSummary.UnreadStatus
            || flight.Review is not { State: ReviewState.Passed } || flight.MergeWhenGreen is not null
            // A repo whose PRs the node never merges by itself (no-auto-merge-repos): its PR-ready card is the person's to press.
            || legs.Models.NoAutoMerge(flight.Repo)
            // A flight in a holding pattern circles: not asked, and the head not marked as tried, so it merges once cleared.
            || flight.Holding is not null
            // A leg still to fly (a review-notes leg, say) is the merge's own refusal: not asked, and the head not marked as tried, so
            // it merges once that leg lands. Asking rang "merge by the node was refused: has legs not done" (PDF446, PIL841, 2026-11-07).
            || state.OpenLegs(flight.Code).Count > 0
            || card.Choices.FirstOrDefault(c => c.Verb == Verbs.Merge) is not { } merge
            // A merge of the flight already in the node's queue, or one that merged this head, is not asked a second time (PIL1271).
            || MergeHeldOrDone(flight.Code, merge)
            // Another merge of its repo holds the turn: asked at a later look, and only an ask made marks the head as tried.
            || legs.TurnHeld(flight.Repo)
            || merge.Args is [{ } droppedHead, ..] && legs.DroppedForConflict(flight.Code, droppedHead))
        {
            return;
        }
        var key = $"{flight.Code} {string.Join(' ', merge.Args ?? [])}";
        // A refusal the person acted on outside the node (approved on GitHub) and closed its card: the head is asked again.
        if (_refusedCards.TryGetValue(key, out var shown) && !state.Cards(openOnly: true).Any(c => c.Id == shown))
        {
            _refusedCards.Remove(key);
            _autoMerged.Remove(key);
            _mergeTries.Remove(key);
        }
        // A passing refusal's backoff has not run out: asked at the look after it.
        if (_mergeTries.TryGetValue(key, out var earlier) && StillWaiting(earlier) || !_autoMerged.Add(key))
        {
            return;
        }
        var result = await legs.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = merge.Target, Args = merge.Args ?? [], Who = "node" }, cancellationToken).ToEndAsync(cancellationToken);
        var refusal = MergeRefusals.Of(result);
        if (refusal is { Class: MergeRefusalClass.NodeWait })
        {
            // The node's own wait (a merge under way, the head to look at again, a review not passed): no card, no decision, and the head
            // is not marked as tried, so a later look asks again once the wait ends.
            _autoMerged.Remove(key);
            return;
        }
        var rule = $"review passed, checks {status ?? "unknown"}";
        var asked = _mergeTries.TryGetValue(key, out var before) ? new List<DateTimeOffset>(before.At) : new List<DateTimeOffset>();
        if (refusal is not null)
        {
            asked.Add(time.GetUtcNow());
        }
        var retrying = refusal is { Class: MergeRefusalClass.Passing } && asked.Count < PassingTriesBeforeRing ? refusal : null;
        // Worked out once: the words of the decision and the stored time of the next try cannot differ by the clock between two calls.
        var nextTry = retrying is { } toRetry ? NextTry(toRetry, result, asked.Count) : default;
        // One row per attempt, its choice saying what happened; a merge already running is no new attempt.
        if (!result.Ok || result.Way != MergeWays.InProgress)
        {
            var (choice, reason) = !result.Ok
                ? ("Wait", $"{rule}; the merge was refused: {LegCommander.OneLine(result.Error ?? "no reason given")}"
                    + (retrying is { } retried ? $"; {RetryWords(retried, result, asked.Count, nextTry)} (try {asked.Count} of {PassingTriesBeforeRing})" : ""))
                : result.Way switch
                {
                    MergeWays.Armed => ("Arm the merge", $"{rule}: armed to merge when they pass"),
                    MergeWays.Queued => ("Join the merge queue", rule),
                    MergeWays.Updated => ("Bring the branch up to date", $"{rule}; the branch was behind its base"),
                    _ => ("Merge", rule),
                };
            state.RecordDecision(Verbs.FlightTarget(flight.Code), DecisionKinds.Merge, $"Merge {flight.Code}'s PR #{flight.PullRequest} now, or wait?",
                ["Merge", "Arm the merge", "Join the merge queue", "Bring the branch up to date", "Wait"], choice, "node", DecisionByKinds.NodeRules, reason);
        }
        if (retrying is { } passing)
        {
            // Passes by itself: the node asks again on its backoff, no card until the third try fails.
            _mergeTries[key] = new MergeTries(asked, nextTry, passing.Action == MergeAction.WaitForRateLimit);
            _autoMerged.Remove(key);
            return;
        }
        if (result.Ok)
        {
            // A success on a retry closes nothing new: the tries are over.
            _mergeTries.Remove(key);
        }
        if (result.Ok && result.Way == MergeWays.Updated)
        {
            // Behind its base: brought up to date and reviewed afresh, which closed the card and offers the merge again. Handled, not refused.
            state.RaiseCard(CardBin.Handled, CardKinds.NodeRan, Verbs.FlightTarget(flight.Code),
                $"{flight.Code}'s PR #{flight.PullRequest} was updated and is reviewed again", result.Made);
            return;
        }
        if (result.Ok && result.Way == MergeWays.InProgress)
        {
            // Another merge of this flight is running: the card stays open, and that first merge's own result updates it. This
            // head is already in _autoMerged, so the node does not ask again for it.
            return;
        }
        if (result.Ok)
        {
            state.CloseCard(card.Id, result.Made is { Length: > 0 } made ? $"by the node: {made}" : "merged", "node");
            state.RaiseCard(CardBin.Handled, CardKinds.NodeRan, Verbs.FlightTarget(flight.Code),
                $"{flight.Code}'s PR #{flight.PullRequest} {(result.Made is { Length: > 0 } ? "is merging" : "merged")}", result.Made);
            return;
        }
        _mergeTries[key] = new MergeTries(asked, time.GetUtcNow());
        RaiseMergeRefused(flight, merge, result, refusal ?? MergeRefusals.Unclassified, asked, key, "by the node");
    }

    /// <summary>
    /// When a passing refusal is asked again: <see cref="PassingBackoff"/> after the <paramref name="tries"/>th failure, except GitHub's rate
    /// limit, which is asked again once it resets (<see cref="GhBudget.UnknownReset"/> from now when GitHub gave no reset, or one
    /// already past, which the limit evidently outlived).
    /// </summary>
    private DateTimeOffset NextTry(MergeRefusal refusal, CommandResult result, int tries)
    {
        var now = time.GetUtcNow();
        if (refusal.Action != MergeAction.WaitForRateLimit)
        {
            return now + PassingBackoff[tries - 1];
        }
        return result.RateLimitResetAt is { } reset && reset > now ? reset : now + GhBudget.UnknownReset;
    }

    /// <summary>What a decision says of the next try of a passing refusal: when the node asks again, and for a rate limit, that it is GitHub's and when it resets.</summary>
    private string RetryWords(MergeRefusal refusal, CommandResult result, int tries, DateTimeOffset next)
    {
        if (refusal.Action != MergeAction.WaitForRateLimit)
        {
            return $"it passes by itself, so the node asks again in {PassingBackoff[tries - 1].TotalMinutes:0} min";
        }
        return result.RateLimitResetAt is { } reset && reset > time.GetUtcNow()
            ? $"GitHub's rate limit stopped it and resets at {reset.ToLocalTime():HH:mm}, so the node asks again then"
            : $"GitHub's rate limit stopped it and gave no reset, so the node asks again at {next.ToLocalTime():HH:mm}";
    }

    /// <summary>
    /// Whether the node's merge queue holds a merge of <paramref name="code"/> (waiting, updating, checks, batched, or handed to GitHub's
    /// queue), or holds one that merged the head <paramref name="merge"/> offers. Such a merge was asked already, by hand, armed at green
    /// or by the node, and the queue drives it: the node's own merge does not ask GitHub a second time. GitHub's read of the PR is not
    /// what stops it, since a merge made earlier in the same look (an armed merge that joined the queue at green) is not in it yet, and
    /// a second ask is a second merge, or a refusal of a merged PR that rings for nothing (PIL1271, MergeArmTests' [63, 63]).
    /// </summary>
    private bool MergeHeldOrDone(string code, CardChoice merge) =>
        state.Merges().FirstOrDefault(m => m.Flight == code) is { } entry
        && (entry.Open || entry.State == MergeEntryState.Merged && merge.Args is [{ Length: > 0 } head, ..] && entry.Head.Length > 0
            && (entry.Head.StartsWith(head, StringComparison.OrdinalIgnoreCase) || head.StartsWith(entry.Head, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The card of a refusal only a person can clear (or a passing one that did not pass in <see cref="PassingTriesBeforeRing"/> tries):
    /// what failed (GitHub's or the node's words, whole), what the node tried and when, and the one thing to do. Its one choice names
    /// that action, never a merge again while the cause holds. With no action to take (a closed PR, GitHub's own text) it is a fact to
    /// read, filed For you with no choice when it is a closed PR, and a ring when the node simply could not classify it (an unknown
    /// failure is not quieter than a known one). <paramref name="how"/> says how the merge was asked: <c>by the node</c>, or <c>armed</c>.
    /// </summary>
    private void RaiseMergeRefused(FlightRow flight, CardChoice merge, CommandResult result, MergeRefusal refusal, List<DateTimeOffset> asked, string key, string how)
    {
        var error = result.Error ?? "no reason given";
        var subject = Verbs.FlightTarget(flight.Code);
        var number = flight.PullRequest;
        var times = string.Join(", ", asked.Select(t => t.ToLocalTime().ToString("HH:mm")));
        var tried = asked.Count == 1 ? $"asked GitHub to merge once, at {times}"
            : $"asked GitHub to merge {asked.Count} times, at {times}";
        var passing = refusal.Class == MergeRefusalClass.Passing;
        // A passing refusal that is a conflict says so, not that GitHub did not answer.
        var conflicting = passing && refusal.Action == MergeAction.ResolveConflict;
        // The one action: its words for the body, its button, and whether pressing it only says "done" (it is done on GitHub or another card).
        var todo = refusal.Action switch
        {
            MergeAction.ApproveOnGitHub => "Approve the PR on GitHub (branch protection needs an approving review); the node asks again once you say you did.",
            MergeAction.ReadChanges => "Read the changes a review on GitHub asks for, then push them or answer them; the node asks again once you say you did.",
            MergeAction.AnswerDesignQuestion => "Answer the design question on its own card, or dismiss it there; the node asks again once you say you did.",
            MergeAction.RerunFailedCheck => "Run the failed check again; if it fails again with no cause of its own, redo the leg.",
            MergeAction.OpenPrAgain => "Open the PR again so the commits the plane holds are pushed and reviewed before it lands.",
            MergeAction.MarkReadyOnGitHub => "The PR is a draft: mark it ready for review on GitHub; the node asks again once you say you did.",
            MergeAction.ResolveConflict => "The PR conflicts with its base and the node's update of the branch did not clear it, so this is no failure of GitHub's: resolve the conflict in the plane (merge the base in), push, and review it again. Merging again does not help while the conflict stands.",
            MergeAction.PrClosed => "Nothing to merge: the PR is closed. Open a new PR from the plane if the work is still wanted.",
            MergeAction.WaitForRateLimit => "GitHub's rate limit stopped every try, each asked again after its reset. Look at when the limit resets (GitHub's words are below) and merge again after it.",
            _ when passing => "Look at GitHub, and merge again once it answers.",
            _ => "Read what GitHub or the node said below; nothing the node can press fixes it.",
        };
        var (label, verb, args, doneElsewhere) = refusal.Action switch
        {
            MergeAction.ApproveOnGitHub => ("I approved it", Verbs.Dismiss, new[] { "approved on GitHub; the node asks again" }, true),
            MergeAction.ReadChanges => ("I read the changes", Verbs.Dismiss, new[] { "read on GitHub; the node asks again" }, true),
            MergeAction.AnswerDesignQuestion => ("I answered it", Verbs.Dismiss, new[] { "answered; the node asks again" }, true),
            MergeAction.RerunFailedCheck => ("Run the check again", Verbs.RerunChecks, merge.Args, false),
            MergeAction.OpenPrAgain => ("Open the PR again", Verbs.OpenPr, Array.Empty<string>(), false),
            MergeAction.MarkReadyOnGitHub => ("I marked it ready", Verbs.Dismiss, new[] { "marked ready on GitHub; the node asks again" }, true),
            MergeAction.ResolveConflict => ((string?)null, string.Empty, Array.Empty<string>(), false),
            MergeAction.PrClosed => ((string?)null, string.Empty, Array.Empty<string>(), false),
            _ when passing => ($"Merge PR #{number} again", Verbs.Merge, merge.Args, false),
            _ => ((string?)null, string.Empty, Array.Empty<string>(), false),
        };
        var detail = $"{error}\n\nWhat the node tried: {tried}.\nWhat to do: {todo}";
        var title = passing ? $"{flight.Code}'s merge {how} was refused {asked.Count} times" : $"{flight.Code}'s merge {how} was refused";
        var summary = $"{todo} {(conflicting ? $"The PR still conflicted with its base after {asked.Count} tries" : passing ? $"GitHub did not take the merge in {asked.Count} tries" : "The merge was refused")}: {LegCommander.OneLine(error)}.";
        var choices = label is null ? [] : new List<CardChoice> { new() { Label = label, Verb = verb, Target = verb == Verbs.Dismiss ? "" : subject, Args = args } };
        // A closed PR is a fact to read (For you); anything else a person must see rings, with a choice or without one.
        var raised = state.RaiseCard(refusal.Action == MergeAction.PrClosed ? CardBin.ForYou : CardBin.Ring, NodeMergeRefused, subject, title, detail, choices, link: flight.PullRequestUrl, summary: summary);
        if (choices.Count == 1 && verb == Verbs.Dismiss)
        {
            // Done on GitHub or on another card: pressing says so and closes this one, and the node asks again at the next look.
            state.UpdateChoices(raised.Id, [choices[0] with { Target = Verbs.CardTarget(raised.Id) }]);
        }
        if (doneElsewhere)
        {
            _refusedCards[key] = raised.Id;
        }
    }
}
