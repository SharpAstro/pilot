using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>Why an earlier review ends when a fresh one starts on the same head.</summary>
    public const string FreshReviewReason = "a fresh review started";

    /// <summary>The review of <paramref name="pr"/>, the latest one, or null; one that left the live state is read from disk (#2280).</summary>
    public PrReviewRow? Of(PrRef pr) => state.FindPrReview(pr.Repo, pr.Number);

    /// <summary>
    /// No session of the node's works on a PR from a fork: it would work in the files of somebody who may not push here, on this computer and
    /// under the person's logins. The person reads such a PR, and merges it, on GitHub.
    /// </summary>
    private static void RefuseForkOf(PrRef pr, PullRequest read)
    {
        if (read.Fork)
        {
            throw new FlightException($"{pr} comes from a fork, and no session of the node's works on one: read it on GitHub and merge it there, or take its commits into a branch of {pr.Repo}, whose PR is reviewed as any");
        }
    }

    // The repos the person was found to have a part in, asked once a run each.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _mayPush = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Nor does one work on a PR of a repo that the person may not push to, whoever's clone lies here: its branches, and the hooks and instructions
    /// in them, are other people's.
    /// </summary>
    private async Task RefuseOthersRepoAsync(PrRef pr, CancellationToken cancellationToken)
    {
        if (_mayPush.ContainsKey(pr.Repo))
        {
            return;
        }
        if (!await github.MayPushAsync(pr.Repo, cancellationToken))
        {
            throw new FlightException($"{pr} is in a repo you may not push to, and no session of the node's works on other people's branches: read it on GitHub");
        }
        _mayPush[pr.Repo] = true;
    }

    /// <summary>Starts a fresh review of <paramref name="pr"/>; says what it started, as <c>started &lt;reviewer&gt; at &lt;head8&gt;</c>.</summary>
    private async Task<string> StartAsync(PrRef pr, CancellationToken cancellationToken)
    {
        var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
        if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            throw new PrNotOpenException($"{pr} is {read.State.ToLowerInvariant()}, not open");
        }
        RefuseForkOf(pr, read);
        await RefuseOthersRepoAsync(pr, cancellationToken);
        if (read.Head.Length == 0 || read.Base.Length == 0)
        {
            throw new FlightException($"gh did not say {pr}'s head and base");
        }
        if (FlightOwner(pr, read.HeadRef, read.Fork) is { } owner)
        {
            throw new FlightException($"{pr} is {owner.Code}'s PR, which has one review, the flight's: mcp__pilot__flight_review {owner.Code}");
        }

        // Admission: a review waits for a free Opus slot, and the sweep starts it; an earlier review's own reviewer does not count against it.
        var took = FixerWaits(pr) ? "; it takes the place of the fixer that waited" : "";
        if (WaitsForSlot(pr, fix: false, Models.Model(RoleModels.Reviewer), Of(pr)?.Reviewer))
        {
            return $"queued: {pr} waits for a free Opus slot{took}";
        }

        // The second read of a design question (pilot #1855): read from the row before it, which EndAsync closes below. The first read left the question
        // open (1), or this is a second read that has given no verdict (still going, or lost in a restart) that a restart or Review again starts over; any other fresh review starts with none, so a
        // new question after a fixer's push gets its own second read.
        int? reads = Of(pr) is { DesignAnswer: null } prior && (prior.DesignReads == 1 || prior is { DesignReads: 2, Verdict: null }) ? 2 : null;
        // A comment since the first review's post answers the question for as long as its second read is open, a restart of that read included.
        var askedAt = reads == 2 ? Of(pr)?.DesignAskedAt : null;

        // One review of a PR at a time: an earlier one, still on or waiting on its card, ends first.
        var pushedSince = Of(pr) is { } before && !string.Equals(before.Head, read.Head, StringComparison.OrdinalIgnoreCase);
        if (Of(pr) is { State: not PrReviewState.Closed } earlier)
        {
            // A push since that review read the PR: the older head's review is superseded by the push, and says so as its cards close.
            await EndAsync(earlier, string.Equals(earlier.Head, read.Head, StringComparison.OrdinalIgnoreCase)
                ? FreshReviewReason
                : $"{LegCommander.SupersededOutcome}the push to {CommitRefs.Short(read.Head)} (the review of {CommitRefs.Short(earlier.Head)} is superseded)", cancellationToken);
        }

        // The fix of an earlier review goes on past a fresh one: its session and worktree are the next round's to end.
        var fixOn = Of(pr);
        var clone = await CloneOfAsync(pr, cancellationToken);
        var fetch = await git.RunAsync(["fetch", "--quiet", "origin", $"pull/{pr.Number}/head"], clone, cancellationToken);
        if (!fetch.Ok)
        {
            throw new FlightException($"git could not fetch {pr}'s head into {clone}: {fetch.Why}");
        }
        // The base too, so the diff is against what the PR goes into now; a base that will not fetch leaves the last one.
        await git.RunAsync(["fetch", "--quiet", "origin", read.Base], clone, cancellationToken);
        if (!(await git.RunAsync(["cat-file", "-e", $"{read.Head}^{{commit}}"], clone, cancellationToken)).Ok)
        {
            throw new FlightException($"{pr}'s head {CommitRefs.Short(read.Head)} was not fetched: it moved while it was; review it again");
        }

        var name = Slug(pr.Name);
        var plane = $"review-{name}-{pr.Number}";
        var worktree = Path.Combine(clone, ".claude", "worktrees", plane);
        // The folder actually used: a sibling when the usual one is held and queued for removal.
        worktree = await planes.PinAsync(clone, worktree, read.Head, cancellationToken);
        plane = Path.GetFileName(worktree);

        var reviewer = $"{options.Machine.ToLowerInvariant()}-review-{name}-{pr.Number}";
        // The fixer fields are read as the row is put, not before the fetches above: a fixer started meanwhile (tianwen#2470) is not dropped from the row.
        var fixNow = Of(pr) ?? fixOn;
        var row = new PrReviewRow
        {
            Repo = pr.Repo,
            Number = pr.Number,
            Title = read.Title.Length > 0 ? read.Title : null,
            Author = read.Author.Length > 0 ? read.Author : null,
            Url = read.Url,
            Base = read.Base,
            Head = read.Head,
            ClonePath = clone,
            Worktree = worktree,
            Reviewer = reviewer,
            State = PrReviewState.Reviewing,
            DesignReads = reads,
            DesignAskedAt = askedAt,
            Fixer = fixNow?.Fixer,
            FixerDue = fixNow?.FixerDue,
            FixerDueConflict = fixNow?.FixerDueConflict,
            FixerJob = fixNow?.FixerJob,
            FixWorktree = fixNow?.FixWorktree,
            FixRound = fixNow?.FixRound,
            FixPushes = fixNow?.FixPushes,
            FixRoundsAllowed = fixNow?.FixRoundsAllowed,
            // Only for the head it was read for: a head someone else moved since takes no answer (pilot #1936).
            FixUntouched = fixNow is { FixUntouched: { } untouched, FixUntouchedHead: { } untouchedHead } && string.Equals(untouchedHead, read.Head, StringComparison.OrdinalIgnoreCase) ? untouched : null,
            FixUntouchedHead = fixNow is { FixUntouchedHead: { } carriedHead } && string.Equals(carriedHead, read.Head, StringComparison.OrdinalIgnoreCase) ? carriedHead : null,
            ConflictTriedHead = fixNow?.ConflictTriedHead,
            PointsFixerHead = fixNow?.PointsFixerHead,
            FixerAdopted = fixNow?.FixerAdopted,
            FixRanSince = fixNow?.FixRanSince,
            FixingConflict = fixNow?.FixingConflict,
            FixWorktreeBorrowed = fixNow?.FixWorktreeBorrowed,
            FixDetached = fixNow?.FixDetached,
            FixLeftWorktree = fixNow?.FixLeftWorktree,
            FixLeftSuperseded = fixNow?.FixLeftSuperseded,
            FixEndedBefore = fixNow?.FixEndedBefore,
            FixSuperseded = fixNow?.FixSuperseded,
            FixHeldCard = fixNow?.FixHeldCard,
            FixHeldKey = fixNow?.FixHeldKey,
            FixCarriedPatch = fixNow?.FixCarriedPatch,
            FixCarriedPatchBase = fixNow?.FixCarriedPatchBase,
            FixResumedWork = fixNow?.FixResumedWork,
            // A stated end holds only at its own head: a review of a new head starts clean (pilot #2100).
            FixStatedEnd = fixNow?.FixStatedEnd is { } stated && string.Equals(stated.Head, read.Head, StringComparison.OrdinalIgnoreCase) ? stated : null,
            FixClaim = fixNow?.FixClaim is { } claim && string.Equals(claim.Head, read.Head, StringComparison.OrdinalIgnoreCase) ? claim : null,
            // The earlier rounds and the follow-up issue go on past a fresh review (pilot #1107): the re-review answers their points.
            Rounds = fixNow?.Rounds,
            FollowUpIssue = fixNow?.FollowUpIssue,
            FollowUpPoints = fixNow?.FollowUpPoints,
            PointsOnPr = fixNow?.PointsOnPr,
            StartedAt = time.GetUtcNow(),
        };
        var tip = await BaseTip.AskAsync(git, github, clone, read.Base, cancellationToken);
        var against = tip ?? $"origin/{read.Base}";
        var commits = await git.RunAsync(["log", "--oneline", $"{against}..HEAD"], worktree, cancellationToken);
        var stat = await git.RunAsync(["diff", "--stat", $"{against}...HEAD"], worktree, cancellationToken);
        var brief = Briefs.ReviewPr(row, new Briefs.PlaneState(commits.Ok ? commits.Output : "", stat.Ok ? stat.Output : "") { Base = tip },
            await github.LoginAsync(cancellationToken), Briefs.Run(Cli, Socket), options.Machine, row.Rounds,
            RebootFileOfPr(row, "reviewer") is { } rebootFile ? (RebootPrep.ReadPathOf(rebootFile.File), rebootFile.Text) : null);
        var rebootRead = RebootFileOfPr(row, "reviewer");
        string job;
        var counting = new object();
        Slots.Begin("review-pr:" + reviewer, counting, reviewer, null, AdmissionRole.Reviewer, Models.Model(RoleModels.Reviewer));
        try
        {
            job = ReadOnStart(rebootRead, await workers.StartAsync(new WorkerStart(reviewer, clone, plane, brief, Models.Model(RoleModels.Reviewer), Models.Effort(RoleModels.Reviewer), Reason: SessionStartReasons.PrReview, Pr: pr.Number), cancellationToken));
        }
        catch (OperationCanceledException)
        {
            // Cut off before its row was written: nothing says a review is on, so no worktree stays and no status was set.
            await planes.RemoveAsync(clone, worktree, CancellationToken.None, force: true);
            throw;
        }
        catch (FlightException ex)
        {
            // A reviewer that did not start leaves no worktree behind for nobody to read.
            await planes.RemoveAsync(clone, worktree, cancellationToken, force: true);
            throw new FlightException(ex.Message.Contains("trust", StringComparison.OrdinalIgnoreCase) && IsCached(clone)
                ? $"{ex.Message}. Claude Code starts no background session in a folder never trusted: run claude in {CloneCache} once and accept its prompt, which covers every clone the node makes there, then review it again"
                : ex.Message);
        }
        finally
        {
            // From here the row (put below) counts it.
            Slots.End("review-pr:" + reviewer, counting);
        }
        state.PutPrReview(row with { ReviewerJob = job });
        // The earlier review's cards are its own: a newer review of the PR overtakes them, whatever state that review ended in. Its design
        // card is the exception: that question is settled or replaced by what the newer review says of it once it is posted (FixAfterPostAsync),
        // so it keeps ringing until then, not closed here as if nothing were known.
        CloseOvertaken(Verbs.PrTarget(pr.Repo, pr.Number), $"a newer review started at {CommitRefs.Short(read.Head)}{(pushedSince ? ", superseded by the push" : "")}", [.. ReviewCardKinds.Where(k => k != DesignKind), PushedUnreviewedKind]);
        state.RaiseCard(CardBin.Handled, StartedKind, Verbs.PrTarget(pr.Repo, pr.Number),
            $"Started {reviewer} on {pr} at {CommitRefs.Short(read.Head)}",
            reads == 2 ? $"in {worktree}. This is the second read of a design question. The first review left a design question with no single option that reaches the criteria; this reviewer is briefed to settle it, and the owner is rung only if it is still open." : $"in {worktree}");
        await SetStatusAsync(row, "pending", "reviewing", read.Url, cancellationToken);
        // The label too (pilot #2021): an earlier read's 'pilot: passed' or 'pilot: changes' is not what stands while this one reads.
        await SetLabelAsync(row, cancellationToken);
        if (read.Draft)
        {
            await SetDraftAsync(row, draft: false, cancellationToken);
        }
        return $"started {reviewer} at {CommitRefs.Short(read.Head)}{took}";
    }

    /// <summary>
    /// The clone <paramref name="pr"/>'s worktree is made in: the repo's clone under the repo roots, by its origin; else the
    /// node's own in <see cref="CloneCache"/>, made the first time and fetched into after.
    /// </summary>
    private async Task<string> CloneOfAsync(PrRef pr, CancellationToken cancellationToken)
    {
        if (repos.Repos().FirstOrDefault(r => string.Equals(r.GitHub, pr.Repo, StringComparison.OrdinalIgnoreCase)) is { } found)
        {
            return found.Path;
        }
        var cached = Path.Combine(CloneCache, pr.Owner, pr.Name);
        if (Directory.Exists(Path.Combine(cached, ".git")))
        {
            return cached;
        }
        if (Directory.Exists(cached))
        {
            // A clone cut short (the node stopped mid-clone) is no clone: it is made again.
            if (RemovalQueue.TryDelete(cached, out var why))
            {
                // Cleared and reused: its queue entry must go, or the next start deletes the fresh clone.
                planes.Queue?.TryOne(cached);
            }
            else
            {
                if (planes.Queue is not { } queue)
                {
                    throw new FlightException($"{cached} holds a clone cut short that could not be removed: {why}");
                }
                // Held: left for the next start, and the clone is made beside it.
                queue.Add(cached, RemovalQueue.CacheKind, pr.Repo, why);
                for (var n = 2; ; n++)
                {
                    cached = Path.Combine(CloneCache, pr.Owner, $"{pr.Name}-{n}");
                    if (Directory.Exists(Path.Combine(cached, ".git")) || RemovalQueue.TryDelete(cached, out _))
                    {
                        break;
                    }
                }
                if (Directory.Exists(Path.Combine(cached, ".git")))
                {
                    return cached;
                }
            }
        }
        await github.CloneAsync(pr.Repo, cached, cancellationToken);
        return cached;
    }

    private bool IsCached(string clone) =>
        Path.GetFullPath(clone).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(CloneCache)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>A repo's name as a worktree and a session name take it: lower case, anything but letters and digits a dash.</summary>
    private static string Slug(string name) =>
        new([.. name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
}

/// <summary>A review that cannot start because its PR is merged or closed: the second read of a design question tells it from a start that failed for another reason.</summary>
internal sealed class PrNotOpenException(string message) : FlightException(message);
