using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>The For-you card of a fixer's work the node could not push to the PR (a refused push, or files never committed); the PR stays held.</summary>
    public const string FixerWorkHeldKind = "pr-fixer-work-held";

    /// <summary>
    /// How long a fixer whose own job has ended (or whose outcome was told) is still read as waiting when it has not taken a turn since: the node
    /// tells it the job's end and it answers, so an end read in that window is not its own (pilot #1309 go-around). As LegWatch's idle grace.
    /// </summary>
    public TimeSpan FixerToldGrace { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// A fixer session that reads Ended but owns a queued or running job (by id, session id, earlier id or name): waiting, not finished. So is one
    /// whose own job ended or was told (<see cref="OwnJobWait.Spoken"/>) after its last turn, within <see cref="FixerToldGrace"/> of that: the node
    /// has not had its answer to the job's end yet, and reading it as ended would spend its one resume on the gap.
    /// </summary>
    private bool FixerWaitsOnJob(SessionRow s)
    {
        // Idle reads as waiting too: a fixer that ended its turn on 'pilot run' stays running and idle until the job's end wakes it, so an idle one with an
        // open own job is left alone, and only one with none is finished (pilot #1327).
        if (s.State is not (SessionState.Ended or SessionState.Idle))
        {
            return false;
        }
        var wait = OwnJobWait.Of(state, s);
        return wait.Open
            || wait.Spoken is { } spoken && (s.LastResponseAt ?? s.StartedAt) < spoken && time.GetUtcNow() - spoken < FixerToldGrace;
    }

    /// <summary>
    /// A fixer session that has finished: Ended, or Idle (its turn over, still running) and not waiting on a job of its own. An idle Claude session never
    /// ends by itself, so waiting for it to end holds its round open until the PR merges (pilot #1327); the sweep ends it instead. An idle one that has
    /// not answered once yet has not begun (a session reads Idle between its start and its first turn), and one whose last turn the API stopped (a usage
    /// limit, an error: <see cref="SessionRow.ApiError"/>) is paused with its work half done and resumes when the limit lifts: neither has finished.
    /// </summary>
    private bool FixerFinished(SessionRow s) => s.State switch
    {
        SessionState.Ended => !EndedNotDone(s) && !FixerWaitsOnJob(s),
        SessionState.Idle => !IdleNotDone(s) && !FixerWaitsOnJob(s),
        _ => false,
    };

    /// <summary>
    /// An ended fixer whose last turn a usage limit stopped, with the reset still ahead, is paused, not finished (pilot #1439). An ended session takes no
    /// further turn, so its error stays for good: once the reset has passed, or when the error is not a limit (overloaded, 5xx), it is finished and takes
    /// the resume-once-then-card path. The node's cuts apply as in <see cref="JobRunner"/>'s retell: a limit ended before its reset (another login, a lift,
    /// usage figures under the limit, a turn answered since) moves the outage's login-change cut, and a row that began before it is not paused.
    /// </summary>
    private bool EndedNotDone(SessionRow s) => s.State == SessionState.Ended
        && AccountLimit.ResetOf(s, time.GetUtcNow(), Gate.Outage?.LoginChangedAt, state.Usage()?.Account?.Email) is not null;

    /// <summary>An idle fixer that is not done: it has taken no first turn, or its last turn died on an API error or a usage-limit pause (pilot #1327).</summary>
    private static bool IdleNotDone(SessionRow s) => s.State == SessionState.Idle && (s.LastResponseAt is null || s.ApiError is { Length: > 0 });

    /// <summary>
    /// The fixer's own session of this PR that is still running, or null: the row's job (or its name, for a row stored before FixerJob), and any other
    /// fixer session (as <see cref="AdmissionGate.IsFixer"/> reads it) for the PR's number in its repo. Read from the session store, not only from the row,
    /// since a row can read no fixer while one works (tianwen#2470, pilot #1291).
    /// </summary>
    private SessionRow? LiveFixerOf(PrReviewRow review) => LiveFixersOf(review).FirstOrDefault();

    /// <summary>The folder the node itself makes for a fixer of <paramref name="review"/>'s PR, whether it is there or not.</summary>
    internal static string OwnFixWorktreeOf(PrReviewRow review) =>
        Path.Combine(review.ClonePath, ".claude", "worktrees", $"fix-{Slug(review.Repo[(review.Repo.IndexOf('/') + 1)..])}-{review.Number}");

    /// <summary>Every live fixer session of the PR (see <see cref="LiveFixerOf"/>): a second one beside the row's own is read, and stopped, with it.</summary>
    private List<SessionRow> LiveFixersOf(PrReviewRow review)
    {
        var clone = review.ClonePath.TrimEnd('\\', '/');
        var folder = Path.GetFileName(clone);
        var name = review.Repo[(review.Repo.IndexOf('/') + 1)..];
        // A fixer whose turn ended on a pilot run job of its own reads Ended but is waiting: the job's end wakes it (pilot #1309, tianwen #2474/#2476).
        // Whether it is this PR's fixer is asked first: the job wait reads every job, and asked of every ended session for every review row it was
        // 204 rows x 102 sessions x 8,574 jobs each sweep, a third of a core on DE1 (2026-11-26).
        return state.Sessions().Where(s => !s.Archived && !s.Gone
            && (review.FixerJob is { } job && string.Equals(s.Id, job, StringComparison.Ordinal)
                || AdmissionGate.IsFixer(s) && s.Pr == review.Number
                   && (string.Equals(s.Repo, folder, StringComparison.OrdinalIgnoreCase) || string.Equals(s.Repo, name, StringComparison.OrdinalIgnoreCase)
                       || s.Cwd.StartsWith(clone + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                       || s.Cwd.StartsWith(clone + '/', StringComparison.OrdinalIgnoreCase)))
            && (s.State is not (SessionState.Ended or SessionState.Failed) || FixerWaitsOnJob(s))).ToList();
    }

    /// <summary>
    /// The fix worktree of a PR the row does not name a fixer for: the row's FixWorktree, else the derived fix-slug-number path, else a live fixer
    /// session's Cwd when it is a worktree under the clone; null when none of them is a folder on disk.
    /// </summary>
    private string? FixWorktreeOf(PrReviewRow review, SessionRow? live)
    {
        // The folder a fixer's work was kept in wins over the derived path: a borrowed holder is not at fix-slug-number (pilot #1439). The row's
        // FixWorktree is where the fixer's session was started, so it is the same folder the session worked in; the session's Cwd below is only the
        // last resort for a row that names neither.
        if (review.FixLeftWorktree is { } leftIn && Planes.IsCheckout(leftIn))
        {
            return leftIn;
        }
        if (review.FixWorktree is { } named && Planes.IsCheckout(named))
        {
            return named;
        }
        var derived = OwnFixWorktreeOf(review);
        if (Planes.IsCheckout(derived))
        {
            return derived;
        }
        var under = Path.Combine(review.ClonePath, ".claude", "worktrees") + Path.DirectorySeparatorChar;
        return live is { Cwd.Length: > 0 } && live.Cwd.Replace('/', Path.DirectorySeparatorChar).StartsWith(under, StringComparison.OrdinalIgnoreCase) && Planes.IsCheckout(live.Cwd) ? live.Cwd : null;
    }

    /// <summary>
    /// A PR that merged with no Fixer on its row, while a fixer of it is live or a fix worktree is on disk (tianwen#2470): the commits past the merged
    /// head carry on as a follow-up PR (<see cref="FollowUpAsync"/>), once per PR and worktree, and what is left is ended. GitHub is asked only for
    /// rows that have such a worktree or session.
    /// </summary>
    private async Task FollowUpMergedWithoutFixerAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        var live = LiveFixerOf(review);
        var worktree = FixWorktreeOf(review, live);
        if (worktree is null && live is null)
        {
            return;
        }
        PullRequest read;
        try
        {
            read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
        }
        catch (FlightException)
        {
            return;
        }
        if (!string.Equals(read.State, "MERGED", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var pr = new PrRef(review.Repo[..review.Repo.IndexOf('/')], review.Repo[(review.Repo.IndexOf('/') + 1)..], review.Number);
        if (worktree is not null && _followedUp.TryAdd($"{review.Repo}#{review.Number}:{worktree}", 0))
        {
            await FollowUpAsync(pr, review, read, cancellationToken, worktree);
        }
        else
        {
            // Every live fixer, not only the first: the second one of the PR is stopped while it works too.
            foreach (var other in LiveFixersOf(review))
            {
                await StopQuietly(other.Id, cancellationToken);
            }
        }
        // Only the folder the node made (the derived fix-slug-number path) is removed; any other is a borrowed holder, someone else's plane.
        var derivedOwn = OwnFixWorktreeOf(review);
        await EndFixerAsync(review with { FixWorktree = worktree, FixWorktreeBorrowed = worktree is null || SamePath(worktree, derivedOwn) ? null : true }, cancellationToken);
    }

    /// <summary>
    /// Why the node must not queue, merge or arm this PR now, or null (pilot #1291): its fixer is live, or its fix worktree holds work the PR's head
    /// does not have. Judged from the facts (the session store and the worktree on disk), not only from the row's Fixer. Commits past the PR's head
    /// with no live fixer are pushed to the PR's branch from that worktree (a plain push, never forced), and the moved head gets a fresh review; a
    /// refused push, or files never committed, is one For-you card, and the PR stays held. So is a fix worktree git could not read all of (a failed
    /// status): it may hold work, so nothing is pushed from it and the card names the folder.
    /// </summary>
    internal async Task<string?> FixerHoldAsync(PrReviewRow review, PullRequest read, CancellationToken cancellationToken)
    {
        var held = await FixerHoldCoreAsync(review, read, cancellationToken);
        if (held is null)
        {
            // No longer held: the next hold of this PR is news again.
            _heldLogged.TryRemove($"{review.Repo}#{review.Number}", out _);
        }
        return held;
    }

    /// <summary>The 'is not queued or merged' line is written once per PR for one cause and head (pilot #1513): the value is head|why, keyed by repo#number.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _heldLogged = new(StringComparer.Ordinal);

    private async Task<string?> FixerHoldCoreAsync(PrReviewRow review, PullRequest read, CancellationToken cancellationToken)
    {
        var pr = new PrRef(review.Repo[..review.Repo.IndexOf('/')], review.Repo[(review.Repo.IndexOf('/') + 1)..], review.Number);
        if (LiveFixerOf(review) is { } live)
        {
            return Held($"its fixer {live.Name} is still working on it");
        }
        if (review.Fixer is not null || review.FixerJob is not null)
        {
            return Held($"{review.Fixer ?? review.FixerJob} is its fixer, and its round is not settled yet");
        }
        if (review.FixerDue == true)
        {
            return Held("its fixer was saved for a reboot and starts again once that is done");
        }
        var worktree = review.FixLeftWorktree ?? review.FixWorktree ?? Path.Combine(review.ClonePath, ".claude", "worktrees", $"fix-{Slug(pr.Name)}-{pr.Number}");
        // A borrowed folder is read like an owned one once its fixer's work was kept (FixLeftWorktree); without that it is someone else's.
        if (review.FixWorktreeBorrowed == true && review.FixLeftWorktree is null)
        {
            return null;
        }
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        var (found, unread) = await ReadWorkPastAsync(worktree, read.Head, cancellationToken);
        // A PR in the merge queue takes no push (GH006): the work is pushed from nowhere and no card rings; the hold is logged only. It goes to a follow-up PR
        // once the PR lands, or takes the usual path below once the PR leaves the queue (pilot #1488). Asked only when the folder holds something.
        // Only committed work waits quietly: uncommitted files, or a folder git cannot read, fall through to the card below.
        if (unread is null && found is { Commits: > 0, Files: 0 } && WhySuperseded(Of(pr) ?? review) is null && read.State.Equals("OPEN", StringComparison.OrdinalIgnoreCase) && await IsQueuedAsync(review, cancellationToken))
        {
            return Held($"{QueuedWhy(pr)}, so its fixer's work in {worktree} is not pushed until then");
        }
        if (unread is not null)
        {
            // A folder git could not read all of may hold work (commits only its HEAD points to): nothing is pushed from it, and the PR is held, with
            // the folder named, until git reads it again or a person removes it.
            return Ring($"git could not read the fix worktree {worktree} ({unread}), so it may hold work the PR does not have{(found is { } some ? $": {some.Line} at least" : "")}",
                $"the node pushes nothing from a folder git cannot read{(WhySuperseded(Of(pr) ?? review) is { } said ? $" ({said})" : "")}; see to the folder, or remove it once its work is safe", unreadable: true);
        }
        if (found is not { } work)
        {
            // Nothing past the PR's head any more (pushed, cleaned or removed): the work-held card is settled before ForgetLeftWorktree drops its id,
            // so the same-hold path can never reopen it (pilot #1514). Closed by kind and subject, which also covers a card raised before FixHeldCard.
            state.CloseCardsThatWentThrough(subject, "the fix worktree holds nothing past the PR's head (its work was pushed or removed)", FixerWorkHeldKind);
            ForgetLeftWorktree(review);
            return null;
        }
        var why = $"the fix worktree {worktree} holds work the PR does not have: {work.Line}";
        // Superseded work is never pushed, queued PR or not: the card offers to keep it as a patch (pilot #2100).
        if (WhySuperseded(Of(pr) ?? review) is { } superseded)
        {
            return Ring(why, $"the node does not push it: {superseded}");
        }
        // A fixer that ended on purpose did not mean its work to be pushed: it is rung about, never pushed by the node (pilot #2100).
        if (review.FixStatedEnd is { } stated && string.Equals(stated.Head, read.Head, StringComparison.OrdinalIgnoreCase))
        {
            return Ring(why, "its fixer ended its round on purpose and did not push it");
        }
        if (work.Commits > 0 && read.HeadRef.Length > 0 && !read.Fork)
        {
            var cause = await PushWorktreeAndReviewAsync(pr, review, read, worktree, work, cancellationToken);
            // GitHub can queue the PR between the read and the push: that refusal is the queue's, not a held card. GH006 is any protected-branch refusal,
            // so a fresh read of the queue confirms it; a PR not queued takes the usual card with the refusal named.
            if (cause is not null && IsQueueRefusal(cause) && await IsQueuedAsync(review, cancellationToken))
            {
                return Held($"{QueuedWhy(pr)} (its push was refused: {LegCommander.OneLine(cause)}), so its fixer's work in {worktree} is not pushed until then");
            }
            return cause is null
                ? Held($"its fixer's work in {worktree} was pushed ({work.Line}); the moved head gets a fresh review")
                : Ring(why, cause);
        }
        return Ring(why, work.Commits > 0 ? "its branch is on a fork, so the node cannot push it" : "it is not committed");

        string Held(string why)
        {
            var seen = $"{read.Head}|{why}";
            if (_heldLogged.TryGetValue($"{review.Repo}#{review.Number}", out var was) && was == seen)
            {
                return why;
            }
            _heldLogged[$"{review.Repo}#{review.Number}"] = seen;
            try
            {
                NodeApp.NodeLog(options).Write($"pr-review: {review.Repo}#{review.Number} is not queued or merged: {why}");
            }
            catch (IOException)
            {
            }
            return why;
        }

        string Ring(string why, string cause, bool unreadable = false)
        {
            // A folder git reads offers the patch (it clears the hold, which Review the PR again cannot); one it cannot read offers only the review.
            var key = $"{worktree}|{read.Head}|{why}";
            var current = Of(pr) ?? review;
            if (current.FixHeldKey == key && current.FixHeldCard is { } cardId && state.Cards().FirstOrDefault(c => c.Id == cardId) is { } earlier)
            {
                // The same work at the same head, found again: the earlier card says it, once (pilot #1513). A person's dismissal stays; the node's
                // own stale-sweep close does not, and the reopening is no refused answer, so no card it closed opens with it.
                if (earlier.State != CardState.Open && !NodeState.IsPersonsDismissal(earlier))
                {
                    state.ReopenCard(cardId, refusedAnswer: false);
                    state.PutWordsOnCard(cardId, "node", "the same hold",
                        $"{cardId} held {pr} for this same work at this same head, and the review or press since did not change the folder {worktree}, so this card is open again instead of a second one. {(unreadable ? "See to the folder by hand, then Review the PR again." : $"{KeepPatchLabel} clears it.")}", null);
                }
                return Held(why);
            }
            var raised = state.RaiseCard(CardBin.ForYou, FixerWorkHeldKind, subject, unreadable ? $"{pr} is held: git cannot read its fixer's worktree" : $"{pr} is held: its fixer left work not pushed",
                $"{why}. {cause}.\nThe PR is not queued or merged until that work is kept or removed. {(unreadable ? "See to the folder by hand, then Review the PR again." : $"{KeepPatchLabel} writes it to a patch file and clears the folder, or see to the folder by hand.")}",
                unreadable ? [new CardChoice { Label = ReviewAgainLabel, Verb = Verbs.ReviewPr, Target = subject }]
                    : FixerMayStart(review) && WhySuperseded(Of(pr) ?? review) is null
                        ? [new CardChoice { Label = KeepPatchLabel, Verb = Verbs.KeepFixPatch, Target = subject }, new CardChoice { Label = HandOnLabel, Verb = Verbs.KeepFixPatch, Target = subject, Args = [HandOnArg] }]
                        : [new CardChoice { Label = KeepPatchLabel, Verb = Verbs.KeepFixPatch, Target = subject }],
                link: review.Url, unpushed: !unreadable && found is { Commits: > 0 },
                summary: unreadable ? $"See to the work in {worktree} by hand: {LegCommander.OneLine(cause)}." : $"Keep the work in {worktree} as a patch and clear it, or see to the folder by hand: {LegCommander.OneLine(cause)}.");
            if (Of(pr) is { } latest)
            {
                state.PutPrReview(latest with { FixHeldCard = raised.Id, FixHeldKey = key });
            }
            return Held(why);
        }
    }

    /// <summary>
    /// Pushes the HEAD of a fix worktree to the PR's own branch, plainly (never forced), then starts the review of the moved head; when that review
    /// cannot start, or GitHub still reads the old head, a For-you card offers it. Returns null once the push landed, else why git could not push.
    /// One block for the hold path (<see cref="FixerHoldAsync"/>) and the person's push-fix choice (<see cref="PushFixAsync"/>).
    /// </summary>
    private async Task<string?> PushWorktreeAndReviewAsync(PrRef pr, PrReviewRow review, PullRequest read, string worktree, WorkPast work, CancellationToken cancellationToken)
    {
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        try
        {
            // A card about this work waits while the push runs (#2220).
            _pushing[subject] = 0;
            GitRun push;
            try
            {
                push = await git.RunAsync(["push", "origin", $"HEAD:refs/heads/{read.HeadRef}"], worktree, cancellationToken);
            }
            finally
            {
                _pushing.TryRemove(subject, out _);
            }
            if (!push.Ok)
            {
                return $"git could not push it: {push.Why}";
            }
            if (Of(pr) is { FixPushes: { } pushedSoFar } pushedRow)
            {
                state.PutPrReview(pushedRow with { FixPushes = pushedSoFar + 1 });
            }
            var now = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
            if (now.Head.Length > 0 && !string.Equals(now.Head, review.Head, StringComparison.OrdinalIgnoreCase))
            {
                RecordFixUntouched(pr, await FixPushUntouchedAsync(review, worktree, now.Head, cancellationToken), now.Head);
                try
                {
                    await StartAsync(pr, cancellationToken);
                }
                catch (FlightException ex)
                {
                    state.RaiseCard(CardBin.ForYou, PushedUnreviewedKind, subject, $"{pr}: the fixer's push has no review yet", ex.Message,
                        [new CardChoice { Label = "Review the fixer's push", Verb = Verbs.ReviewPr, Target = subject }], link: review.Url);
                }
            }
            else
            {
                // GitHub still read the old head right after the push: no review can start from that read, and the next sweep would note
                // the newer head and leave the row, so nothing would review the push. The person's card starts it.
                RaiseOnce(pr, review, CardBin.ForYou, PushedUnreviewedKind, subject, $"{pr}: the fixer's push has no review yet",
                    $"The node pushed the fixer's work from {worktree} ({work.Line}), but GitHub still read the PR's head as {CommitRefs.Short(now.Head.Length > 0 ? now.Head : read.Head)}, so no review started on the push.",
                    [new CardChoice { Label = "Review the fixer's push", Verb = Verbs.ReviewPr, Target = subject }],
                    summary: $"Review {pr} again: the node pushed its fixer's work, and GitHub had not shown the new head yet.");
            }
            ForgetLeftWorktree(review);
            return null;
        }
        catch (Exception ex) when (ex is FlightException or System.ComponentModel.Win32Exception or IOException)
        {
            return $"git could not push it: {ex.Message}";
        }
    }

    /// <summary>The kept folder's work is pushed or gone: the row stops naming it, so a later commit of the folder's real owner is not read as the fixer's.</summary>
    private void ForgetLeftWorktree(PrReviewRow review)
    {
        if ((review.FixLeftWorktree is not null || review.FixHeldKey is not null || review.FixLeftSuperseded is not null) && Of(PrRef.Of(review.Repo, review.Number)) is { } latest
            && (latest.FixLeftWorktree is not null || latest.FixHeldKey is not null || latest.FixLeftSuperseded is not null))
        {
            state.PutPrReview(latest with { FixLeftWorktree = null, FixLeftSuperseded = null, FixHeldCard = null, FixHeldKey = null });
        }
    }

    /// <summary>The label of the ended card's choice that pushes the kept worktree's commits.</summary>
    public const string PushFixLabel = "Push its commits";

    /// <summary>The label of the choice, on the work-held card and on the ended card for a worktree git cannot read, that reviews the PR again.</summary>
    public const string ReviewAgainLabel = "Review the PR again";

    /// <summary>
    /// push-fix: a plain push of the commits a fixer left in its kept fix worktree to the PR's branch, then a review of the moved head. Refused while a
    /// fixer is live, for a PR that is not open or is from a fork, with no commits past the PR's head, or when the PR's head is no ancestor of the
    /// worktree's HEAD (the head moved: the work stays where it is). The worktree is never removed here.
    /// </summary>
    private async Task<string> PushFixAsync(PrRef pr, CancellationToken cancellationToken)
    {
        var review = Of(pr) ?? throw new FlightException($"{pr} has no review on this node");
        if (LiveFixerOf(review) is { } live)
        {
            throw new FlightException($"{pr}'s fixer {live.Name} is still working on it; its commits are pushed once it ends");
        }
        var read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
        if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"{pr} is {read.State.ToLowerInvariant()}, not open: nothing is pushed to it");
        }
        if (read.Fork || read.HeadRef.Length == 0)
        {
            throw new FlightException($"{pr}'s branch is on a fork, so the node cannot push to it");
        }
        if (await IsQueuedAsync(review, cancellationToken))
        {
            throw new FlightException($"{QueuedWhy(pr)}: nothing is pushed to it now, and its fixer's commits go to a follow-up PR once it lands");
        }
        var worktree = FixWorktreeOf(review, null) ?? throw new FlightException($"{pr} has no kept fix worktree on disk to push from");
        if (WhySuperseded(review) is { } superseded)
        {
            throw new FlightException($"nothing is pushed from {worktree}: {superseded}");
        }
        var work = await WorkPastAsync(worktree, read.Head, cancellationToken);
        if (work is not { Commits: > 0 })
        {
            throw new FlightException($"{worktree} has no commits past {pr}'s head {CommitRefs.Short(read.Head)} to push");
        }
        var ancestor = await git.RunAsync(["merge-base", "--is-ancestor", read.Head, "HEAD"], worktree, cancellationToken);
        if (!ancestor.Ok)
        {
            throw new FlightException($"{pr}'s head {CommitRefs.Short(read.Head)} is not an ancestor of the HEAD in {worktree}: the head moved, so a plain push would be refused. The work stays in {worktree}: bring the PR head into it by hand (git fetch origin, then git merge origin/{read.HeadRef} there), then Fix it or Push its commits");
        }
        var cause = await PushWorktreeAndReviewAsync(pr, review, read, worktree, work, cancellationToken);
        if (cause is null)
        {
            return $"pushed {work.Line} from {worktree}; the moved head gets a review";
        }
        // GH006 is any protected-branch refusal: only a fresh read that finds the PR queued names the queue as its cause.
        throw IsQueueRefusal(cause) && await IsQueuedAsync(review, cancellationToken) ? new FlightException($"{QueuedWhy(pr)}: {cause}") : new FlightException(cause);
    }

    /// <summary>The label of the work-held card's choice that keeps the folder's work as a patch and clears it.</summary>
    public const string KeepPatchLabel = "Keep as a patch";

    /// <summary>The Handled notice naming the patch a person kept a fixer's work in.</summary>
    public const string FixerWorkPatchedKind = "pr-fixer-work-patched";

    /// <summary>
    /// keep-fix-patch: writes everything the PR's fix worktree holds past the PR's head (changed and untracked files, and any commits) to a patch file
    /// under <c>&lt;data&gt;/fix-patches</c>, then removes the node's own folder (a borrowed one is left in place) and forgets it, so the PR is no longer
    /// held. Refused while a fixer is live, for a folder git cannot read, or when no base can be found; the folder is untouched then. Never a git stash:
    /// the stash stack is shared by every worktree of the clone.
    /// </summary>
    private async Task<string> KeepFixPatchAsync(PrRef pr, CommandRequest command, CancellationToken cancellationToken)
    {
        var review = Of(pr) ?? throw new FlightException($"{pr} has no review on this node");
        var handOn = command.Args.Contains(HandOnArg, StringComparer.OrdinalIgnoreCase);
        if (handOn && !FixerMayStart(review))
        {
            throw new FlightException($"{pr}'s review did not ask for changes and left no points to make, so no fixer starts; nothing was kept or removed");
        }
        if (handOn && WhySuperseded(review) is { } superseded)
        {
            throw new FlightException($"{superseded}, so no fixer is handed it; nothing was kept or removed. {KeepPatchLabel} keeps it");
        }
        if (LiveFixerOf(review) is { } live)
        {
            throw new FlightException($"{pr}'s fixer {live.Name} is still working on it; its work is kept once it ends");
        }
        if (review.Fixer is not null || review.FixerJob is not null)
        {
            throw new FlightException($"{review.Fixer ?? review.FixerJob} is {pr}'s fixer, and its round is not settled yet");
        }
        var read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
        var worktree = FixWorktreeOf(review, null) ?? throw new FlightException($"{pr} has no fix worktree on disk to keep");
        var (work, unread) = await ReadWorkPastAsync(worktree, read.Head, cancellationToken);
        if (unread is not null)
        {
            throw new FlightException($"git could not read {worktree} ({unread}), so nothing is kept or removed; see to the folder by hand");
        }
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        var derivedOwn = Path.Combine(review.ClonePath, ".claude", "worktrees", $"fix-{Slug(pr.Name)}-{pr.Number}");
        var own = SamePath(worktree, derivedOwn);
        if (work is not { } held)
        {
            if (own)
            {
                await RemoveOwnFixWorktreeAsync(review, worktree, cancellationToken);
            }
            ForgetLeftWorktree(review);
            state.CloseCardsThatWentThrough(subject, "the folder holds nothing past the PR's head", FixerWorkHeldKind);
            var nothing = $"{worktree} holds nothing past {pr}'s head {CommitRefs.Short(read.Head)}, so there is nothing to keep; the hold is cleared";
            return handOn ? $"{nothing}; {await StartCarryingAsync(pr, cancellationToken)}" : nothing;
        }
        var (patch, baseCommit) = await SaveWorkPatchAsync(pr, worktree, read.Head, held, own, cancellationToken);
        string folderNote;
        if (own)
        {
            await RemoveOwnFixWorktreeAsync(review, worktree, cancellationToken);
            folderNote = $"{worktree} is removed";
        }
        else
        {
            folderNote = $"{worktree} is a borrowed folder and is left in place";
        }
        ForgetLeftWorktree(review);
        state.CloseCardsThatWentThrough(subject, $"its work was kept as {patch}", FixerWorkHeldKind);
        state.RaiseCard(CardBin.Handled, FixerWorkPatchedKind, subject, $"{pr}: its fixer's work is kept as a patch",
            $"{held.Line}\nPatch: {patch}\nBase: {baseCommit} (apply with git apply --3way on that commit). {folderNote}. The patch is removed by a later save after {FixPatchKeep.TotalDays:0} days unless a PR still carries it.");
        var kept = $"kept {held.Line} as {patch} (base {CommitRefs.Short(baseCommit)}); {folderNote}";
        if (!handOn)
        {
            return kept;
        }
        RecordCarriedPatch(pr, patch, baseCommit);
        return $"{kept}; {await StartCarryingAsync(pr, cancellationToken)}";
    }

    /// <summary>The argument of keep-fix-patch that hands the work on: after the patch is kept the PR's next fixer starts on the new head, its brief naming the patch.</summary>
    public const string HandOnArg = "fix";

    /// <summary>The label of the work-held card's choice that keeps the work as a patch and starts a fixer on the head the PR has now.</summary>
    public const string HandOnLabel = "Hand to a new fixer";

    /// <summary>Whether a fixer may start on this review now, as <c>FixAsync</c> requires: it asked for changes, or left points a fixer makes.</summary>
    private static bool FixerMayStart(PrReviewRow review) =>
        string.Equals(review.Verdict, "changes", StringComparison.OrdinalIgnoreCase) || ReviewFollowUp.ToMake(review).Count > 0;

    /// <summary>Records the patch on the PR's row, for the next fixer's brief; the fixer start clears it.</summary>
    private void RecordCarriedPatch(PrRef pr, string patch, string baseCommit)
    {
        if (Of(pr) is { } latest)
        {
            state.PutPrReview(latest with { FixCarriedPatch = patch, FixCarriedPatchBase = baseCommit });
        }
    }

    /// <summary>Starts the fixer after a kept patch; a start that fails keeps the patch recorded, and the result says so.</summary>
    private async Task<string> StartCarryingAsync(PrRef pr, CancellationToken cancellationToken)
    {
        try
        {
            var row = Of(pr) ?? throw new FlightException($"{pr} has no review row to start a fixer on");
            return await PassingNoFixerAsync(pr, row, passed => StartFixerAsync(pr, passed, cancellationToken));
        }
        catch (FlightException ex)
        {
            return $"no fixer started ({ex.Message}); the patch stays recorded for the next one";
        }
    }

    /// <summary>
    /// The one save both paths call (the person's keep-fix-patch and the moved-head stop): writes everything <paramref name="worktree"/> holds past
    /// <paramref name="head"/> (the PR's head for the hold, the reviewed head for the moved-head stop) to a patch under <c>&lt;data&gt;/fix-patches</c>.
    /// Returns the patch's path and the commit it applies on; throws a <see cref="FlightException"/> saying why it could not be saved, the folder untouched
    /// (a borrowed folder's staging is undone). Never a git stash: the stash stack is shared by every worktree of the clone.
    /// </summary>
    private async Task<(string Patch, string Base)> SaveWorkPatchAsync(PrRef pr, string worktree, string head, WorkPast held, bool own, CancellationToken cancellationToken)
    {
        if (!Planes.IsCheckout(worktree))
        {
            throw new FlightException($"{worktree} is no worktree of its own (no .git there), so git would read the checkout around it; nothing is staged");
        }
        // The base: HEAD when the work is files only; else the PR's head when HEAD contains it, else the merge base of the two.
        string baseCommit;
        if (held.Commits == 0)
        {
            var headRun = await git.RunAsync(["rev-parse", "HEAD"], worktree, cancellationToken);
            baseCommit = headRun.Ok ? headRun.Output.Trim() : throw new FlightException($"git could not read HEAD of {worktree}: {headRun.Why}; the folder is left as it is");
        }
        else if ((await git.RunAsync(["merge-base", "--is-ancestor", head, "HEAD"], worktree, cancellationToken)).Ok)
        {
            baseCommit = head;
        }
        else
        {
            var mergeBase = await git.RunAsync(["merge-base", "HEAD", head], worktree, cancellationToken);
            baseCommit = mergeBase.Ok && mergeBase.Output.Trim().Length > 0
                ? mergeBase.Output.Trim()
                : throw new FlightException($"{worktree} shares no base with {pr}'s head {CommitRefs.Short(head)} that git can find, so no patch is made; the folder is left as it is");
        }
        var folder = Path.Combine(Path.GetFullPath(options.DataFolder), "fix-patches", pr.Owner);
        var stamp = time.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var patch = Path.Combine(folder, $"{pr.Name}-{pr.Number}-{CommitRefs.Short(baseCommit)}-{stamp}.patch");
        var raw = patch + ".diff";
        PruneOldPatches(PathFolder.Of(folder));
        try
        {
            Directory.CreateDirectory(folder);
            // The index is the folder's own: what it staged before is written to a tree first and read back after the diff, so the staging made for the
            // diff leaves no trace (a plain reset would also unstage what the folder's owner had staged). A conflicted index writes no tree: a borrowed
            // folder is then refused untouched, and an owned one (removed next) goes on.
            var tree = await git.RunAsync(["write-tree"], worktree, cancellationToken);
            if (!tree.Ok && !own)
            {
                throw new FlightException($"git could not read the index of {worktree}: {tree.Why}; the borrowed folder is left as it is");
            }
            var add = await git.RunAsync(["add", "-A"], worktree, cancellationToken);
            if (!add.Ok)
            {
                throw new FlightException($"git could not stage the work of {worktree}: {add.Why}; the folder is left as it is");
            }
            var diff = await git.RunAsync(["diff", "--cached", "--binary", $"--output={raw}", baseCommit], worktree, cancellationToken);
            if (tree.Ok && tree.Output.Trim().Length > 0)
            {
                await git.RunAsync(["read-tree", tree.Output.Trim()], worktree, cancellationToken);
            }
            if (!diff.Ok || !File.Exists(raw) || new FileInfo(raw).Length == 0)
            {
                throw new FlightException($"git made no patch of {worktree}: {(diff.Ok ? "it came out empty" : diff.Why)}; the folder is left as it is");
            }
            var header = $"# Patch kept by pilot from the fix worktree of {pr}.\n# PR head: {head}\n# Base commit: {baseCommit}\n# Folder: {worktree}\n# Work: {held.Line}\n# Apply: git checkout {baseCommit}, then git apply --3way <this file>\n\n";
            await File.WriteAllBytesAsync(patch, [.. System.Text.Encoding.UTF8.GetBytes(header), .. await File.ReadAllBytesAsync(raw, cancellationToken)], cancellationToken);
            File.Delete(raw);
            if ((await File.ReadAllBytesAsync(patch, cancellationToken)).Length == 0)
            {
                throw new FlightException($"the patch {patch} read back empty; the folder is left as it is");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FlightException($"the patch could not be written to {patch}: {ex.Message}; the folder is left as it is");
        }
        return (patch, baseCommit);
    }

    /// <summary>How long a kept patch stays in <c>&lt;data&gt;/fix-patches</c> before the next save removes it (pilot #1513); one a PR's row still carries is never removed.</summary>
    public TimeSpan FixPatchKeep { get; init; } = TimeSpan.FromDays(30);

    private void PruneOldPatches(string root)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }
            var carried = state.PrReviews().Select(r => r.FixCarriedPatch).OfType<string>().Where(p => p.Length > 0).Select(p => Path.GetFullPath(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var cut = time.GetUtcNow().UtcDateTime - FixPatchKeep;
            foreach (var file in Directory.EnumerateFiles(root, "*.patch", SearchOption.AllDirectories))
            {
                if (File.GetLastWriteTimeUtc(file) < cut && !carried.Contains(Path.GetFullPath(file)))
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A patch that will not go is tried again at the next save; it never stops a save.
        }
    }

    /// <summary>Removes the node's own fix worktree after its work is safe in a patch; a folder git will not let go is refused, with why.</summary>
    private async Task RemoveOwnFixWorktreeAsync(PrReviewRow review, string worktree, CancellationToken cancellationToken)
    {
        string? held;
        try
        {
            held = await planes.RemoveAsync(review.ClonePath, worktree, cancellationToken, force: true);
        }
        catch (FlightException ex)
        {
            held = ex.Message;
        }
        if (held is not null)
        {
            throw new FlightException($"the patch is written, but {worktree} could not be removed: {held}; the hold stays as it was");
        }
    }
}
