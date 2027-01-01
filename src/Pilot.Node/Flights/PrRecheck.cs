using Microsoft.Extensions.Hosting;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The <see cref="PilotMarks.Recheck"/> label (#286): a person puts it on any open PR of a repo the node tracks to have pilot
/// look at it again, whoever worked on it. The node does not list PRs for it: it looks at what <see cref="PullRequestWatch"/> reads
/// (its batched search returns each PR's labels), as often as the watch reads, at no GitHub call of its own, and at a flight's own
/// PR when <see cref="PrChecks"/> reads it (<see cref="Noticed"/>). A label in such a list only says where to look: the list may be a while old, or
/// another node's, so a recheck first reads the one PR from GitHub itself, and does nothing when the label is not on it. A labelled PR is this node's when it holds the flight on the
/// PR's branch, else its own review of the PR, else no peer node of the LAN does (a peer that does not answer holds nothing:
/// whichever node sees the label first takes it). One recheck of a PR runs at a time. A label seen again after the recheck
/// consumed it runs it once more, and one put back while it runs runs it once more after it, never two at once. A recheck that
/// leaves the label on (it could not run, or a peer has the PR) is not run again until the label has been seen gone, so a PR
/// that cannot be rechecked is not tried every look. A repo the watch did not read (its batch failed or was rate-limited) is
/// not looked at: what the recheck knew of its labels stands.
/// </summary>
public sealed class PrRecheck : IHostedService
{
    private readonly NodeState state;
    private readonly IGitHub github;
    private readonly PrReviews reviews;
    private readonly RepoCatalog repos;
    private readonly LegCommander? legs;
    private readonly CancellationTokenSource _stopping = new();

    public PrRecheck(NodeState state, IGitHub github, PrReviews reviews, RepoCatalog repos, LegCommander? legs = null, PullRequestWatch? watch = null)
    {
        this.state = state;
        this.github = github;
        this.reviews = reviews;
        this.repos = repos;
        this.legs = legs;
        if (watch is not null)
        {
            watch.Looked += Looked;
        }
    }

    /// <summary>Where this says what it would have said on stderr: the node's log (pilot #416), nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The Handled line a recheck leaves, saying what it found.</summary>
    public const string HandledKind = "pr-recheck";

    /// <summary>The For-you card said when a recheck could not run; its label is kept.</summary>
    public const string FailedKind = "pr-recheck-failed";

    /// <summary>The For-you card of a recheck that did nothing and whose word about it GitHub refused on the PR (pilot #2022).</summary>
    public const string UnsaidKind = "pr-recheck-unsaid";

    /// <summary>What opens a recheck's comment on a PR: it is the node's own word, posted under the person's login, and answers no question.</summary>
    public const string CommentMark = "<!-- pilot:recheck -->";

    /// <summary>The nodes this one reaches; null, or none held, leaves the PR to this node.</summary>
    public IFleet? Fleet { get; set; }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    private enum Outcome
    {
        /// <summary>The label is gone or replaced: the recheck is over.</summary>
        Consumed,

        /// <summary>The label stays on the PR, and is not acted on again until it has been seen gone.</summary>
        Kept,
    }

    private sealed class Entry(string repo, string path, int number)
    {
        public string Repo { get; } = repo;

        public string Path { get; } = path;

        public int Number { get; } = number;

        public bool Running;

        /// <summary>Peers that did not answer the last look for a holder; a failure card names them.</summary>
        public List<string> Silent { get; } = [];

        public bool Stale;

        // Seen gone during a run: a label seen again after that was put back.
        public bool GoneSeen;

        // Whether a label put back during a run is on the PR, read when it was seen: the run waits for the answer at its end, and true runs it once more. Null: it could not be read.
        public Task<bool?>? PutBack;

        public Task? Task;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A PR as the Handled line says it: <c>pilot#253</c>.</summary>
    private static string Short(string repo, int number) => $"{repo[(repo.IndexOf('/') + 1)..]}#{number}";

    private static bool HasLabel(IEnumerable<string> labels) => labels.Contains(PilotMarks.Recheck, StringComparer.OrdinalIgnoreCase);

    private string? PathOf(string repo) =>
        repos.Repos().FirstOrDefault(r => string.Equals(r.GitHub, repo, StringComparison.OrdinalIgnoreCase))?.Path;

    /// <summary>
    /// One read of the watch: <paramref name="readRepos"/> are the repos it answered for and <paramref name="prs"/> their open PRs.
    /// A labelled PR of a read repo is present, an entry of a read repo that is not labelled is gone, and a repo not read is left as
    /// it was. A recheck this starts runs on, see <see cref="WhenIdleAsync"/>. Costs no GitHub call.
    /// </summary>
    public void Looked(string[] readRepos, PullRequestRow[] prs)
    {
        var read = new HashSet<string>(readRepos, StringComparer.OrdinalIgnoreCase);
        var mine = prs.Where(p => read.Contains(p.Repo)).ToArray();
        var labelled = mine.Where(p => HasLabel(p.Labels)).ToArray();
        var start = new List<Entry>();
        // A repo with no clone here has no path to act from and is not this node's to recheck.
        var paths = labelled.Select(p => p.Repo).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(r => r, PathOf, StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (var gone in _entries.Values.Where(e => read.Contains(e.Repo) && !labelled.Any(p => p.Number == e.Number && string.Equals(p.Repo, e.Repo, StringComparison.OrdinalIgnoreCase))).ToList())
            {
                Seen(gone, present: false);
                if (!gone.Running)
                {
                    _entries.Remove(Key(gone.Repo, gone.Number));
                }
            }
            foreach (var pr in labelled)
            {
                if (paths[pr.Repo] is not { } path)
                {
                    continue;
                }
                var key = Key(pr.Repo, pr.Number);
                if (!_entries.TryGetValue(key, out var entry))
                {
                    _entries[key] = entry = new Entry(pr.Repo, path, pr.Number);
                }
                if (Seen(entry, present: true))
                {
                    start.Add(entry);
                }
            }
        }
        Start(start);
        Error.WriteLine($"pr recheck: looked at {mine.Length} PRs of {read.Count} repos, {labelled.Length} labelled '{PilotMarks.Recheck}', 0 GitHub calls");
    }

    /// <summary>
    /// A read of one flight's own PR by another part of the node (it shows its labels at no call of its own): a PR that carries the
    /// label starts its recheck at once, one that does not is seen gone.
    /// </summary>
    public void Noticed(string repo, string path, int number, bool labelled)
    {
        var start = new List<Entry>();
        lock (_gate)
        {
            var key = Key(repo, number);
            if (!_entries.TryGetValue(key, out var entry))
            {
                if (!labelled)
                {
                    return;
                }
                _entries[key] = entry = new Entry(repo, path, number);
            }
            if (Seen(entry, labelled))
            {
                start.Add(entry);
            }
            else if (!labelled && !entry.Running)
            {
                _entries.Remove(key);
            }
        }
        Start(start);
    }

    private void Start(List<Entry> start)
    {
        foreach (var entry in start)
        {
            var token = _stopping.Token;
            var task = Task.Run(() => RunAsync(entry, token), CancellationToken.None);
            lock (_gate)
            {
                entry.Task = task;
            }
        }
    }

    private static string Key(string repo, int number) => $"{repo}#{number}";

    /// <summary>What a look found of one PR's label; true when a recheck is to start now. Held under the gate.</summary>
    private bool Seen(Entry entry, bool present)
    {
        if (!present)
        {
            entry.Stale = false;
            entry.GoneSeen = entry.Running;
            return false;
        }
        if (entry.Running)
        {
            if (entry.GoneSeen)
            {
                entry.GoneSeen = false;
                // Read now and not after the run: the label the run leaves the PR with takes this one off.
                entry.PutBack = Task.Run(() => IsPutBackAsync(entry, _stopping.Token), CancellationToken.None);
            }
            return false;
        }
        if (entry.Stale)
        {
            return false;
        }
        entry.Running = true;
        entry.GoneSeen = false;
        return true;
    }

    /// <summary>Waits until no recheck runs, the ones a running one asked for after it included.</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_gate)
            {
                running = [.. _entries.Values.Where(e => e.Running).Select(e => e.Task).OfType<Task>()];
            }
            if (running.Length == 0)
            {
                return;
            }
            await Task.WhenAll(running);
        }
    }

    /// <summary>
    /// Whether a label that a look showed put back is on the PR, as this node reads it: the look may be another node's. Null when it cannot be read: it is
    /// asked again at the next look that shows it, by the run still going or, once that has ended, by a new one.
    /// </summary>
    private async Task<bool?> IsPutBackAsync(Entry entry, CancellationToken cancellationToken)
    {
        try
        {
            return HasLabel((await github.PullRequestOfAsync(entry.Repo, entry.Number, cancellationToken)).Labels ?? []);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                entry.GoneSeen = entry.Running;
            }
            await Error.WriteLineAsync($"pr recheck: {Short(entry.Repo, entry.Number)} could not be read for a label put back: {ex.Message}");
            return null;
        }
    }

    private async Task RunAsync(Entry entry, CancellationToken cancellationToken)
    {
        var putBack = false;
        do
        {
            var outcome = Outcome.Kept;
            try
            {
                outcome = await RecheckAsync(entry, putBack, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                lock (_gate)
                {
                    entry.Running = false;
                }
                return;
            }
            catch (Exception ex)
            {
                Fail(entry, ex.Message, null);
            }
            putBack = await IsAskedAgainAsync(entry, outcome);
        }
        while (putBack);
    }

    // Whether the label was put back while the recheck ran. If not, the recheck is over, and that is noted in the same hold of the gate, so no look falls between the two.
    private async Task<bool> IsAskedAgainAsync(Entry entry, Outcome outcome)
    {
        var unread = false;
        while (true)
        {
            Task<bool?> read;
            lock (_gate)
            {
                if (entry.PutBack is not { } putBack)
                {
                    entry.Running = false;
                    // A label put back that could not be read is not one this recheck left on the PR: the next look that shows it runs it again.
                    entry.Stale = outcome == Outcome.Kept && !unread;
                    return false;
                }
                (read, entry.PutBack) = (putBack, null);
            }
            var onPr = await read;
            if (onPr == true)
            {
                return true;
            }
            unread = onPr is null;
        }
    }

    /// <param name="putBack">Whether the label was read on the PR already, while the recheck before this one ran: the label that one left has taken it off since.</param>
    private async Task<Outcome> RecheckAsync(Entry entry, bool putBack, CancellationToken cancellationToken)
    {
        entry.Silent.Clear();
        PullRequest pr;
        try
        {
            pr = await github.PullRequestOfAsync(entry.Repo, entry.Number, cancellationToken);
        }
        catch (FlightException ex)
        {
            Fail(entry, ex.Message, null);
            return Outcome.Kept;
        }
        if (!putBack && !HasLabel(pr.Labels ?? []))
        {
            await Error.WriteLineAsync($"pr recheck: {Short(entry.Repo, entry.Number)} was listed with '{PilotMarks.Recheck}', but does not carry it on GitHub now: nothing done");
            return Outcome.Consumed;
        }

        if (OwnFlight(entry) is { } flight)
        {
            return await ForFlightAsync(entry, flight, pr, cancellationToken);
        }
        if (OwnReview(entry) is { } review)
        {
            return await ForReviewedAsync(entry, review, pr, cancellationToken);
        }
        if (await PeerHasAsync(entry, cancellationToken) is { } peer)
        {
            // Its node looks at the same label and takes it; this one leaves it there.
            await Error.WriteLineAsync($"pr recheck: {Short(entry.Repo, entry.Number)} is {peer}'s, left to it");
            return Outcome.Kept;
        }

        if (!string.Equals(pr.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            await github.RemoveLabelAsync(entry.Path, entry.Number, PilotMarks.Recheck, cancellationToken);
            Handled(entry, $"already {pr.State.ToLowerInvariant()}", pr.Url);
            return Done(entry);
        }
        if (await github.MergeQueueAsync(entry.Path, entry.Number, cancellationToken) is { State: "OPEN", Queued: true })
        {
            await reviews.WriteLabelAsync(entry.Path, entry.Repo, entry.Number, pr.Head, PilotMarks.Queued, cancellationToken);
            Handled(entry, "already queued", pr.Url);
            return Done(entry);
        }

        // A PR pilot never touched: reviewed as 'pilot review pr' does.
        var subject = Verbs.PrTarget(entry.Repo, entry.Number);
        var started = await StartReviewOfAsync(entry, pr, subject, cancellationToken);
        if (!started.Ok)
        {
            Fail(entry, started.Error ?? "the review did not start", pr.Url);
            return Outcome.Kept;
        }
        await reviews.WriteLabelAsync(entry.Path, entry.Repo, entry.Number, pr.Head, PilotMarks.Reviewing, cancellationToken);
        Handled(entry, "review started", pr.Url);
        return Done(entry);
    }

    /// <summary>
    /// Starts the review of a PR the recheck found: a flight's PR has one review, the flight's, so it is started the way
    /// <c>flight review</c> starts it (PIL483); any other PR is reviewed by <c>review-pr</c>.
    /// </summary>
    private Task<CommandResult> StartReviewOfAsync(Entry entry, PullRequest pr, string subject, CancellationToken cancellationToken)
    {
        var parts = entry.Repo.Split('/');
        if (legs is not null && reviews.FlightOwner(new PrRef(parts[0], parts[1], entry.Number), pr.HeadRef, pr.Fork) is { } owner)
        {
            return legs.RunAsync(new CommandRequest { Verb = Verbs.StartReview, Target = Verbs.FlightTarget(owner.Code), Who = "node" }, cancellationToken).ToEndAsync(cancellationToken);
        }
        return reviews.RunAsync(new CommandRequest { Verb = Verbs.ReviewPr, Target = subject, Who = "node" }, cancellationToken).ToEndAsync(cancellationToken);
    }

    private FlightRow? Now(string code) => state.Flights().FirstOrDefault(f => f.Code == code);

    /// <summary>Says what the recheck did and leaves the PR with the one <c>pilot:</c> label for where it stands, in place of the recheck's.</summary>
    private Task<Outcome> FinishAsync(Entry entry, PullRequest pr, string? said, string? label, CancellationToken cancellationToken) =>
        FinishWithAsync(entry, pr, said, () => label is null
            ? github.RemoveLabelAsync(entry.Path, entry.Number, PilotMarks.Recheck, cancellationToken)
            : reviews.WriteLabelAsync(entry.Path, entry.Repo, entry.Number, pr.Head, label, cancellationToken), cancellationToken);

    /// <summary>
    /// As <see cref="FinishAsync"/> for a flight whose review stands: the label is chosen and written inside PrMarks' per-flight gate
    /// (<see cref="PrMarks.VerdictLabel"/>: fixing while a leg flies), so a round's worker recorded meanwhile cannot be overwritten (PIL1898).
    /// </summary>
    private Task<Outcome> FinishVerdictAsync(Entry entry, PullRequest pr, string? said, string code, CancellationToken cancellationToken) =>
        FinishWithAsync(entry, pr, said, () => legs?.SetVerdictLabelAsync(code, entry.Path, entry.Number, cancellationToken) ?? Task.CompletedTask, cancellationToken);

    // A null said: the caller has left its Handled line already.
    private async Task<Outcome> FinishWithAsync(Entry entry, PullRequest pr, string? said, Func<Task> write, CancellationToken cancellationToken)
    {
        if (said is not null)
        {
            Handled(entry, said, pr.Url);
        }
        try
        {
            await write();
        }
        catch (FlightException ex)
        {
            Fail(entry, $"{said ?? "nothing to do"}, but its label could not be set ({ex.Message})", pr.Url);
            return Outcome.Kept;
        }
        return Done(entry);
    }

    /// <summary>
    /// A recheck that does nothing: the Handled line and the label as <see cref="FinishAsync"/> leaves them, and one comment on the PR saying at which head,
    /// why and what would move it on, so the person who asked sees more than a label that vanished (pilot #2022). A refused comment is a For-you card.
    /// </summary>
    private async Task<Outcome> NothingAsync(Entry entry, PullRequest pr, string said, string reason, string next, Func<Task<Outcome>> finish, CancellationToken cancellationToken)
    {
        var head = CommitRefs.Short(pr.Head);
        var subject = Verbs.PrTarget(entry.Repo, entry.Number);
        try
        {
            await github.CommentIssueAsync(entry.Path, entry.Number, $"{CommentMark}\npilot rechecked this PR at {head} and did nothing: {reason}.\nWhat moves it on: {next}.", cancellationToken);
            state.CloseCardsAbout(subject, "said on the PR", UnsaidKind);
        }
        catch (FlightException ex)
        {
            state.CloseCardsAbout(subject, "tried again", UnsaidKind);
            state.RaiseCard(CardBin.ForYou, UnsaidKind, subject, $"The recheck of {Short(entry.Repo, entry.Number)} could not be said on the PR",
                $"At {head} it did nothing: {reason}. What moves it on: {next}.\nGitHub refused the comment: {ex.Message}", link: pr.Url);
        }
        Handled(entry, said, pr.Url);
        return await finish();
    }

    /// <summary>
    /// A recheck on a PR with a flight of this node's, GitHub read afresh and one thing done, in this order: a conflict or a PR
    /// behind its base has the base merged in as the queue-conflict path does, red checks on a passed review send it back as changes, a head
    /// the review never read is reviewed, and a passed, green, clean one goes to the merge by the usual rule. The explicit ask
    /// bypasses <see cref="PrChecks"/>' once-a-head sets, which it leaves as they are.
    /// </summary>
    private async Task<Outcome> ForFlightAsync(Entry entry, FlightRow flight, PullRequest listed, CancellationToken cancellationToken)
    {
        if (legs is null)
        {
            Fail(entry, "this node holds no way to move a flight's PR", listed.Url);
            return Outcome.Kept;
        }
        if (FlightWaiting.OnHoldText(flight) is { } onHold)
        {
            // The owner's hold (#771): the node takes no step for the flight, a recheck included.
            Fail(entry, $"{flight.Code} is {onHold}; mcp__pilot__flight_unground {flight.Code} releases it", listed.Url);
            return Outcome.Kept;
        }
        var pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
        if (pr is null || pr.Number != entry.Number)
        {
            Fail(entry, $"{flight.Branch} has no PR #{entry.Number} on GitHub", listed.Url);
            return Outcome.Kept;
        }
        if (!string.Equals(pr.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            await github.RemoveLabelAsync(entry.Path, entry.Number, PilotMarks.Recheck, cancellationToken);
            Handled(entry, $"already {pr.State.ToLowerInvariant()}", pr.Url);
            return Done(entry);
        }
        var merge = await github.MergeStateAsync(entry.Path, entry.Number, cancellationToken);
        var summary = await github.ChecksSummaryAsync(entry.Path, entry.Number, cancellationToken);
        var checks = summary?.Status;
        var code = flight.Code;
        var head = CommitRefs.Short(pr.Head);
        var subject = Verbs.FlightTarget(code);

        if (merge is { Kind: MergeKinds.Queued })
        {
            return await FinishAsync(entry, pr, "already in the merge queue", PilotMarks.Queued, cancellationToken);
        }

        if (pr.Mergeable == "CONFLICTING" || merge is { Kind: MergeKinds.Conflicts or MergeKinds.Behind })
        {
            if (await legs.BringUpToDateAsync(code, cancellationToken) is not { } why)
            {
                var onto = (Now(code)?.Base ?? flight.Base).Replace("origin/", "", StringComparison.Ordinal);
                var restarted = Now(code)?.Review is { State: ReviewState.Passed, ReviewedHead: { Length: > 0 } kept } ? $"its review carried over to {CommitRefs.Short(kept)}"
                    : Now(code)?.Review?.ReviewedHead is { Length: > 0 } read ? $"review restarted at {CommitRefs.Short(read)}" : "its review has not started yet";
                return await FinishVerdictAsync(entry, pr, $"brought up to date with {onto}, {restarted}", code, cancellationToken);
            }
            // A merge that conflicts is a worker's to resolve as PrChecks hands it (told if a leg flies, else the last leg goes round), and the Handled line says so too.
            var notSent = await legs.ResolveConflictAsync(code, why, cancellationToken);
            return await FinishVerdictAsync(entry, pr, $"{why}{(notSent is null ? $": {LegCommander.WorkerResolves}" : $" ({notSent})")}", code, cancellationToken);
        }

        // Any review state but one still reading the head (PIL270): a done flight's red CI goes round by the node, passed or not.
        // The CI word: the pilot/review status alone is no red CI (pilot #1897); `checks` still counts it where the PR is judged ready.
        var redWhenDone = summary?.Ci == ChoiceStatus.Failing && flight.Review is not { State: ReviewState.Reviewing }
            && state.Legs(code) is { Length: > 0 } doneLegs && doneLegs.All(l => l.State == LegState.Done);
        if (redWhenDone
            && await legs.OutsideReviewOnlyAsync(flight, entry.Number, head, cancellationToken))
        {
            // Only an outside review that never reached a model is red (pilot #1283): not sent back; its Handled card says why.
            return await FinishVerdictAsync(entry, pr, $"only the outside review is red at {head}, and it never reached a model: nothing sent back", code, cancellationToken);
        }

        if (redWhenDone
            && await legs.NetworkRerunStepAsync(flight, entry.Number, head, cancellationToken) is { } networkStep)
        {
            // A network error in a setup step is no code fault (pilot #1992): the run is running again once, nothing sent back.
            return await FinishVerdictAsync(entry, pr, $"checks failed at {head} on {LegCommander.NetworkWords(networkStep)}, and nothing was sent back", code, cancellationToken);
        }

        if (redWhenDone)
        {
            var why = await legs.ChecksFailedAsync(code, pr.Head, cancellationToken);
            if (LegCommander.IsNotSent(why))
            {
                return await FinishVerdictAsync(entry, pr, $"checks failed at {head}: {why}, asked again at the next look", code, cancellationToken);
            }
            if (why is not null)
            {
                var failChoices = legs.ChecksFailedChoices(code, pr.Head, entry.Number);
                state.RaiseCard(CardBin.Ring, "pr-checks-failed", subject, LegCommander.ChecksFailedTitle(code, entry.Number, summary?.FailedName, why), why, failChoices, link: pr.Url,
                    summary: legs.ChecksFailedSummary(code, entry.Number, why, failChoices));
            }
            return await FinishVerdictAsync(entry, pr, why is null ? $"checks failed at {head}, sent back as changes" : $"checks failed at {head}, not sent back ({why}), rung", code, cancellationToken);
        }

        var review = flight.Review;
        if (review is null || review.ReviewedHead is { Length: > 0 } reviewed && pr.Head.Length > 0 && !string.Equals(reviewed, pr.Head, StringComparison.OrdinalIgnoreCase))
        {
            var started = await legs.RunAsync(new CommandRequest { Verb = Verbs.StartReview, Target = subject, Who = "node" }, cancellationToken).ToEndAsync(cancellationToken);
            if (!started.Ok)
            {
                Fail(entry, started.Error ?? "the review did not start", pr.Url);
                return Outcome.Kept;
            }
            var restarted = Now(code)?.Review?.ReviewedHead is { Length: > 0 } read ? $"review restarted at {CommitRefs.Short(read)}" : "its review waits for a window to start";
            return await FinishVerdictAsync(entry, pr, $"head {head} was not the one reviewed, {restarted}", code, cancellationToken);
        }

        if (review.State == ReviewState.Passed && checks == ChoiceStatus.Passing && merge is null or { IsReady: true })
        {
            if (legs.Models.NoAutoMerge(flight.Repo))
            {
                return await FinishAsync(entry, pr, $"passed and green at {head}, but {flight.Repo} is never merged by the node: left to you", PilotMarks.Passed, cancellationToken);
            }
            var merged = await legs.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = subject, Args = [pr.Head], Who = "node" }, cancellationToken).ToEndAsync(cancellationToken);
            if (!merged.Ok)
            {
                Fail(entry, $"passed and green, but the merge was refused: {merged.Error}", pr.Url);
                return Outcome.Kept;
            }
            if (merged.Way == MergeWays.Updated)
            {
                return await FinishAsync(entry, pr, $"passed and green, but behind its base: brought up to date and reviewed afresh", null, cancellationToken);
            }
            if (merged.Way == MergeWays.InProgress)
            {
                // A merge of this flight is already running: not merged yet. The recheck ends here with the label taken off and a
                // Handled line that says so; the running merge reports its own result on the flight's card.
                return await FinishAsync(entry, pr, $"a merge is already running at {head}", null, cancellationToken);
            }
            if (merged.Way == MergeWays.Armed)
            {
                // GitHub did not answer, or the merge waits for a check: it stays armed on the flight and the node asks again.
                return await FinishAsync(entry, pr, $"passed and green, the merge waits at {head}: {merged.Made}", PilotMarks.Passed, cancellationToken);
            }
            return merged.Way is null
                ? await FinishAsync(entry, pr, $"passed and green, merged at {head}", null, cancellationToken)
                : await FinishAsync(entry, pr, $"passed and green, queued for merge at {head}", PilotMarks.Queued, cancellationToken);
        }

        var (standing, next) = review.State switch
        {
            ReviewState.Passed => checks == ChoiceStatus.Pending ? ("its checks are still running", "it is merged once they pass")
                : ("GitHub does not show it ready to merge", "it is merged once GitHub does"),
            ReviewState.Changes => ("its review asks for changes", "a push that answers them is reviewed"),
            _ => ("its review is still reading it", "that review's verdict"),
        };
        return await NothingAsync(entry, pr, $"nothing to do at {head}: {standing}", standing, next,
            () => FinishVerdictAsync(entry, pr, null, code, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// A recheck on a PR this node reviewed with <c>review-pr</c>, GitHub read afresh, in this order: a PR no longer open loses
    /// the label; one in the merge queue is left there; a head other than the review's is reviewed afresh; a conflict (or a PR
    /// behind its base) on the controller's own branch (author the gh login, in the base repo) has the base merged in and is reviewed
    /// afresh, and on anyone's else, or one whose merge of the base conflicts, is a For-you card (a flight's own branch is the flight path's);
    /// a passed, green one goes to the merge queue by <see cref="PrReviews.QueueWhenGreenAsync"/>'s rule.
    /// </summary>
    private async Task<Outcome> ForReviewedAsync(Entry entry, PrReviewRow review, PullRequest pr, CancellationToken cancellationToken)
    {
        var subject = Verbs.PrTarget(entry.Repo, entry.Number);
        if (!string.Equals(pr.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            await github.RemoveLabelAsync(entry.Path, entry.Number, PilotMarks.Recheck, cancellationToken);
            Handled(entry, $"already {pr.State.ToLowerInvariant()}", pr.Url);
            return Done(entry);
        }
        if (await github.MergeQueueAsync(entry.Path, entry.Number, cancellationToken) is { State: "OPEN", Queued: true })
        {
            return await FinishAsync(entry, pr, "already queued", PilotMarks.Queued, cancellationToken);
        }

        var head = CommitRefs.Short(pr.Head);
        var stands = await reviews.LabelOfAsync(review, cancellationToken);
        // The head that was read, not the row's: a carried pass moves the row to a commit nobody read (pilot #2022). A review running reads its row's.
        var readHead = review.State == PrReviewState.Reviewing ? review.Head
            : review is { Verdict: null, Rounds: null or [] } ? "" : PrReviews.LastReadHead(review);
        if (pr.Head.Length > 0 && !string.Equals(readHead, pr.Head, StringComparison.OrdinalIgnoreCase))
        {
            if (reviews.LiveFixerName(review) is { } fixing)
            {
                var left = $"{fixing} is on it";
                return await NothingAsync(entry, pr, $"nothing to do at {head}: {left}", left, "its push is reviewed, or its end leaves a card",
                    () => FinishAsync(entry, pr, null, PilotMarks.Fixing, cancellationToken), cancellationToken);
            }
            {
                // The review started next settles the design question the old head's review asked, so its card is left for that review.
                reviews.CloseCardsPastHead(review, pr.Head, newerReviewFollows: true);
            }
            var was = CommitRefs.Short(readHead.Length > 0 ? readHead : review.Head);
            var started = await StartReviewOfAsync(entry, pr, subject, cancellationToken);
            if (!started.Ok)
            {
                Fail(entry, started.Error ?? "the review did not start", pr.Url);
                return Outcome.Kept;
            }
            return await FinishAsync(entry, pr, $"head {head} was not the one reviewed ({was}), review restarted", PilotMarks.Reviewing, cancellationToken);
        }

        var merge = await github.MergeStateAsync(entry.Path, entry.Number, cancellationToken);
        if (pr.Mergeable == "CONFLICTING" || merge is { Kind: MergeKinds.Conflicts or MergeKinds.Behind })
        {
            var what = merge is { Kind: MergeKinds.Behind } && pr.Mergeable != "CONFLICTING" ? "is behind its base" : "conflicts with its base";
            var login = await github.LoginAsync(cancellationToken);
            var own = login is { Length: > 0 } && string.Equals(pr.Author, login, StringComparison.OrdinalIgnoreCase);
            string? tried = null;
            if (own)
            {
                // The controller's own branch in the base repo: pilot merges its base in and pushes plainly, as it does a flight's.
                var parts = entry.Repo.Split('/');
                switch (await reviews.MergeBaseIntoOwnBranchAsync(new PrRef(parts[0], parts[1], entry.Number), pr, cancellationToken))
                {
                    case null:
                        var started = await StartReviewOfAsync(entry, pr, subject, cancellationToken);
                        if (!started.Ok)
                        {
                            Fail(entry, $"{pr.Base} merged in, but the review did not start: {started.Error}", pr.Url);
                            return Outcome.Kept;
                        }
                        state.CloseCardsAbout(subject, "its base merged in", ConflictKind);
                        return await FinishAsync(entry, pr, $"{pr.Base} merged in, review restarted", PilotMarks.Reviewing, cancellationToken);
                    case { Conflicts: var conflicts, Why: var why }:
                        tried = why;
                        // A passed review of the controller's own PR: a conflict the base merge cannot settle is the node's to fix (pilot #1776), with nobody asked.
                        if (conflicts && review.State != PrReviewState.Reviewing && review.Verdict is "approve" or "comment"
                            && await reviews.TakeBaseInAsync(review, pr, cancellationToken, conflictKnown: why) is { } acted)
                        {
                            state.CloseCardsAbout(subject, "the node is taking the base in", ConflictKind);
                            return await FinishAsync(entry, pr, $"{what}, its review passed: {acted}", stands, cancellationToken);
                        }
                        break;
                }
            }
            state.CloseCardsAbout(subject, "looked at again", ConflictKind);
            state.RaiseCard(CardBin.ForYou, ConflictKind, subject, $"{Short(entry.Repo, entry.Number)} {what}",
                $"It is not pilot's branch to update{(tried is null ? (string.IsNullOrEmpty(pr.Author) ? "" : $": it is {pr.Author}'s") : $" (yours, but {tried})")}. Bring it up to date with its base and push, and it is looked at again with the label.", link: pr.Url);
            return await FinishAsync(entry, pr, tried is null ? $"{what}, not pilot's branch to update: a card asks you" : $"{what}, its base not merged in ({tried}): a card asks you", PilotMarks.Conflicts, cancellationToken);
        }

        if (review.State != PrReviewState.Reviewing && review.Verdict is "approve" or "comment" && review.QueuedAt is null)
        {
            // The queue watch decides once; a recheck is a new ask, so what it noted before is cleared and it decides again.
            var fresh = state.UpdatePrReview(review, row => row with { QueueNote = null }) ?? review with { QueueNote = null };
            // Outside the sweep's lock on purpose: a direct merge ends the review here, and a sweep ending it at the same moment is harmless (EndAsync is idempotent).
            var held = await reviews.QueueWhenGreenAsync(fresh, cancellationToken);
            if (held is not null)
            {
                // Held for its fixer (pilot #1291): the hold's own words, not "its checks are still running".
                return await NothingAsync(entry, pr, $"nothing queued at {head}: {held}", held, "it is queued once that no longer holds",
                    () => FinishAsync(entry, pr, null, stands, cancellationToken), cancellationToken);
            }
            var now = reviews.Of(new PrRef(entry.Repo.Split('/')[0], entry.Repo.Split('/')[1], entry.Number)) ?? fresh;
            if (now.QueuedAt is not null)
            {
                return await FinishAsync(entry, pr, $"passed and green, queued for merge at {head}", PilotMarks.Queued, cancellationToken);
            }
            if (now.QueueNote is { } note)
            {
                return await NothingAsync(entry, pr, $"nothing queued at {head}: {note}", note, "a push, or clearing what that names; then put 'pilot: recheck' on again",
                    () => FinishAsync(entry, pr, null, stands, cancellationToken), cancellationToken);
            }
        }
        // Changes asked for and nobody fixing them: the fixer is what the recheck asks for. tianwen #1857's could not start (its
        // branch was checked out elsewhere); once that was cleared, the label was taken off with nothing started.
        string? noFixer = null;
        if (review.State != PrReviewState.Reviewing && review.Verdict == "changes" && review.Fixer is null
            && (noFixer = await reviews.WhyNoFixerAsync(new PrRef(entry.Repo.Split('/')[0], entry.Repo.Split('/')[1], entry.Number), review, cancellationToken)) is null)
        {
            var fixing = await reviews.RunAsync(new CommandRequest { Verb = Verbs.FixPr, Target = subject, Who = "node" }, cancellationToken);
            if (!fixing.Ok)
            {
                Fail(entry, $"its review {PrReviews.VerdictSaid(review, at: false)}, but the fixer did not start: {fixing.Error}", pr.Url);
                return Outcome.Kept;
            }
            return await FinishAsync(entry, pr, $"its review {PrReviews.VerdictSaid(review, at: false)} at {head}, fixer started", PilotMarks.Changes, cancellationToken);
        }
        if (noFixer is not null && review.State != PrReviewState.Reviewing && review.Verdict == "changes" && review.Fixer is null)
        {
            reviews.RingNoFixer(new PrRef(entry.Repo.Split('/')[0], entry.Repo.Split('/')[1], entry.Number), review, noFixer);
        }
        var (standing, next) = review.State == PrReviewState.Reviewing ? ("its review is still reading it", "that review's verdict")
            : review.Verdict == "changes" ? (noFixer is null ? ($"its review {PrReviews.VerdictSaid(review, at: false)}, and its fixer is on it", "the fixer's push is reviewed")
                : ($"its review {PrReviews.VerdictSaid(review, at: false)}, and no fixer starts: {noFixer}", "a push that answers them is reviewed"))
            : (ReviewFollowUp.ToMake(review).Count == 0 ? "its checks are still running" : $"its review {PrReviews.VerdictSaid(review)}, and its checks are still running", "it is queued once they pass");
        return await NothingAsync(entry, pr, $"nothing to do at {head}: {standing}", standing, next,
            () => FinishAsync(entry, pr, null, stands, cancellationToken), cancellationToken);
    }

    /// <summary>The For-you card a recheck raises on a reviewed PR that conflicts with its base.</summary>
    public const string ConflictKind = "pr-recheck-conflicts";

    private Outcome Done(Entry entry)
    {
        state.CloseCardsAbout(Verbs.PrTarget(entry.Repo, entry.Number), "rechecked", FailedKind);
        return Outcome.Consumed;
    }

    private void Handled(Entry entry, string said, string? link) =>
        state.RaiseCard(CardBin.Handled, HandledKind, Verbs.PrTarget(entry.Repo, entry.Number), $"recheck of {Short(entry.Repo, entry.Number)}: {said}", link: link);

    /// <summary>The label is kept, and a For-you card says why the recheck could not run; one card per PR, replaced by the next try.</summary>
    private void Fail(Entry entry, string why, string? link)
    {
        var subject = Verbs.PrTarget(entry.Repo, entry.Number);
        state.CloseCardsAbout(subject, "tried again", FailedKind);
        var silent = entry.Silent.Count == 0 ? "" : $" Could not reach: {string.Join(", ", entry.Silent)}.";
        state.RaiseCard(CardBin.ForYou, FailedKind, subject, $"The recheck of {Short(entry.Repo, entry.Number)} could not run",
            $"{why}.{silent} The label stays on the PR; take it off and put it back to try again.", link: link);
    }

    private FlightRow? OwnFlight(Entry entry) =>
        state.Flights().FirstOrDefault(f => f.State != FlightState.Landed && IsFlightOf(f, entry.Repo, entry.Number));

    private static bool IsFlightOf(FlightRow flight, string repo, int number) => PeerHolds.IsFlightOf(flight, repo, number);

    private PrReviewRow? OwnReview(Entry entry) =>
        state.FindPrReview(entry.Repo, entry.Number);

    /// <summary>The endpoint of a peer that holds a flight on, or a review of, the PR; null when none does. A peer that does not answer holds nothing for this.</summary>
    private Task<string?> PeerHasAsync(Entry entry, CancellationToken cancellationToken) =>
        PeerHolds.HolderAsync(Fleet, entry.Repo, entry.Number, entry.Silent, Error, "pr recheck", cancellationToken);
}
