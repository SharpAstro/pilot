using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's merge queue (<see cref="MergeRow"/>): one entry per flight, in order per repo. A merge asked for (by hand, armed at
/// green, or by the node's own rules) adds or refreshes the flight's entry; the entry is taken when no other entry of its repo is being updated
/// or merged and none that joined before it still waits (one at a time, in order). It is then looked at, and brought up to date by
/// plain git only where there is no GitHub merge queue or GitHub reports a conflict or Behind (a queue builds the PR on the latest base itself);
/// it merges only with a passed review at its head and green checks (<see cref="MergeAsync"/>); an entry whose checks run, or
/// whose review is fresh, waits in <see cref="MergeEntryState.Checks"/> for the node's look (<see cref="LookAtMergesAsync"/>).
/// </summary>
public sealed partial class LegCommander
{
    // The flights whose merge command is under way here, by code: only those hold a repo's turn, so an entry left by a node that
    // went away holds nothing.
    private readonly HashSet<string> _active = new(StringComparer.Ordinal);
    private readonly Lock _turns = new();
    private TaskCompletionSource _turnChanged = NewTurn();

    private static TaskCompletionSource NewTurn() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The turn a running command took (the flight it enqueued), set by MergeAsync and given back when the command ends; a command
    // refused before it enqueued holds none, so it never gives back another command's. Answered once the merge had its answer
    // (GitHub's merge call returned, or a green batch landed it): a merging entry is then the landing's or GitHub's queue's to end.
    private sealed class HeldTurn
    {
        public string? Code { get; set; }

        public bool Answered { get; set; }

        /// <summary>How the merge that merged did it (by GitHub, found merged already, with a batch), for the one node.log line the command ends with.</summary>
        public string? How { get; set; }

        /// <summary>The head that GitHub merged for this command; null when it merged none, or found it merged already.</summary>
        public string? Head { get; set; }
    }

    private readonly AsyncLocal<HeldTurn?> _held = new();

    // Merge batches (the merge-batch setting): the batch branch's builder; the flights a green batch landed with the base's direct
    // push, by code (their commands take it as their merge); and the flights a batch was tried for, never batched again (a red or
    // conflicting batch falls back to them one at a time).
    private MergeBatcher? _batcher;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _landedInBatch = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _batchTried = new(StringComparer.Ordinal);

    // Repos whose last batch's CI never started, until when they are not batched again: each new merge command would otherwise build
    // a batch there and hold the repo's turn for the start budget, only to fall back again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _batchCold = new(StringComparer.Ordinal);

    /// <summary>How long a repo is not batched after a batch whose CI never started.</summary>
    public static readonly TimeSpan BatchColdFor = TimeSpan.FromHours(1);

    /// <summary>Builds and checks batch branches; a test sets how often it looks at the batch's CI.</summary>
    public MergeBatcher Batcher
    {
        get => _batcher ??= new MergeBatcher(git, github, options.Machine);
        set => _batcher = value;
    }

    private void Signal()
    {
        TaskCompletionSource old;
        lock (_turns)
        {
            old = _turnChanged;
            _turnChanged = NewTurn();
        }
        old.TrySetResult();
    }

    /// <summary>A merge command is done with the flight's turn.</summary>
    private void Leave(string code)
    {
        lock (_turns)
        {
            _active.Remove(code);
        }
        _batchTried.TryRemove(code, out _);
        Signal();
    }

    /// <summary>
    /// Adds the flight's entry to its repo's queue, or gives the one it has the new head and method (it keeps its place, and who
    /// asked for it, while it stands in the queue: the node asking a person's merge again does not make it the node's own; a left
    /// one starts again at the back). The flight holds its repo's turn from here, until its command ends.
    /// </summary>
    private MergeRow Enqueue(FlightRow flight, string head, string method, string by)
    {
        var existing = state.Merges().FirstOrDefault(m => m.Flight == flight.Code);
        var at = time.GetUtcNow();
        // An entry still open keeps who added it and when: asked once here, the row read twice below.
        var standing = existing is { Open: true } ? existing : null;
        var row = new MergeRow
        {
            Flight = flight.Code, Repo = flight.Repo, Pr = flight.PullRequest, Head = head, Method = method, State = MergeEntryState.Waiting,
            By = standing?.By ?? by, AddedAt = standing?.AddedAt ?? at, ChangedAt = at,
        };
        lock (_turns)
        {
            _active.Add(flight.Code);
        }
        state.PutMerge(row);
        state.Renumber(flight.Repo);
        ShowMergingOf(row, null);
        return row;
    }

    // Only an entry still in the queue moves: one that left (dropped when its command was given up mid-batch) is never opened again.
    // While the flight's command drives the entry, its card says what the merge waits for (cardNote, else the state's own words).
    private void SetEntry(string code, MergeEntryState to, string? why, bool awaitsReview = false, string? head = null, string? cardNote = null)
    {
        if (state.Merges().FirstOrDefault(m => m.Flight == code) is { Open: true } held)
        {
            var moved = held with { State = to, Why = why, AwaitsReview = awaitsReview, Head = head ?? held.Head, ChangedAt = time.GetUtcNow() };
            state.PutMerge(moved);
            state.Renumber(held.Repo);
            ShowMergingOf(moved, cardNote);
        }
    }

    // The Merge choice a card offered before a merge command took it, by card id, so a refusal can put it back.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CardChoice> _beforeMerging = new(StringComparer.Ordinal);

    // What an entry waits for, in the words of a card's Merge note; empty while the merge itself runs (the card says Merging…, no note);
    // null for a state that says nothing of the kind.
    private string? WaitsFor(MergeRow entry)
    {
        switch (entry.State)
        {
            case MergeEntryState.Waiting:
                lock (_turns)
                {
                    var behind = state.Merges().Where(m => m.Repo == entry.Repo && m.Flight != entry.Flight && m.Open && _active.Contains(m.Flight)
                            && (m.State is MergeEntryState.Updating or MergeEntryState.Merging or MergeEntryState.Batched
                                || m.State == MergeEntryState.Waiting && (m.AddedAt, m.Flight).CompareTo((entry.AddedAt, entry.Flight)) < 0))
                        .OrderBy(m => m.State is MergeEntryState.Updating or MergeEntryState.Merging or MergeEntryState.Batched ? 0 : 1).ThenBy(m => m.AddedAt).FirstOrDefault();
                    return behind is null ? "waiting its turn" : $"waiting its turn behind {behind.Flight}";
                }
            case MergeEntryState.Updating:
                // Taken is not updated: the base is merged in only where the node really does it, which says so itself (LegCommander.cs).
                return "looking at the PR";
            case MergeEntryState.Checks:
                return "waiting for checks";
            case MergeEntryState.Batched:
                return "in a batch";
            case MergeEntryState.Merging:
                // The chip's own label says it ("Merging…"): an empty note leaves it alone, where "merging" read "Merging… merging" (#1802).
                return "";
            default:
                return null;
        }
    }

    private void ShowMergingOf(MergeRow entry, string? note)
    {
        bool driven;
        lock (_turns)
        {
            driven = _active.Contains(entry.Flight);
        }
        if (driven && (note ?? WaitsFor(entry)) is { } says)
        {
            ShowMerging(entry.Flight, says.Length > 0 ? says : null);
        }
    }

    /// <summary>Takes the entry out of its queue with <paramref name="why"/>: a conflict, a failed check, a refusal.</summary>
    public void DropMerge(string code, string why) => state.EndMerge(code, MergeEntryState.Dropped, why);

    /// <summary>Whether a merge command of the flight is under way: its cards say Merging, and the PR look leaves them alone.</summary>
    public bool IsMerging(string code)
    {
        lock (_turns)
        {
            return _active.Contains(code);
        }
    }

    /// <summary>
    /// Whether a merge command of <paramref name="repo"/> is under way: one asked there now would wait for the repo's turn inside its
    /// command (for as long as a batch's CI runs), so the node's own look asks it at a later look instead of waiting on it.
    /// </summary>
    public bool TurnHeld(string repo)
    {
        lock (_turns)
        {
            return _active.Count > 0 && state.Merges().Any(m => m.Repo == repo && m.Open && _active.Contains(m.Flight));
        }
    }

    /// <summary>
    /// Ends every open entry that nothing drives, with a why: one waiting, updating or batched whose flight has no merge command under
    /// way (left by a node that went away, or by a command given up) ends with <paramref name="why"/>, and one waiting for its checks
    /// whose merge is no longer armed ends too. A merging one is left alone: GitHub's own queue may hold it, and the landing ends it,
    /// or <see cref="EndLeftQueue"/> when GitHub lets it go unmerged (one whose own command died is ended by <see cref="EndUnfinishedAsync"/>).
    /// Run at node start and at each look, so <c>pilot merges</c> lists no entry in flight that nobody works on, and no place is counted
    /// for one.
    /// </summary>
    public void EndLeftMerges(string why)
    {
        lock (_turns)
        {
            // Under the turns' lock: a command adds itself before its entry is put, and sets its entry's last state before it leaves.
            foreach (var entry in state.Merges().Where(m => m.Open && !_active.Contains(m.Flight)))
            {
                var left = entry.State switch
                {
                    MergeEntryState.Waiting or MergeEntryState.Updating or MergeEntryState.Batched => why,
                    MergeEntryState.Checks when !entry.AwaitsReview && state.Flights().FirstOrDefault(f => f.Code == entry.Flight) is not { MergeWhenGreen: not null }
                        => "its merge is no longer armed: merge again once the PR is ready",
                    _ => null,
                };
                if (left is not null)
                {
                    DropMerge(entry.Flight, left);
                }
            }
        }
    }

    /// <summary>
    /// Ends the flight's entry that is merging through GitHub's merge queue when GitHub let it go unmerged (<paramref name="why"/>:
    /// taken out of the queue, or the PR closed), as <see cref="PrChecks"/> sees it. Only an entry no merge command of this node
    /// drives; the repo's later entries move up.
    /// </summary>
    public void EndLeftQueue(string code, string why, string? sparedHead = null)
    {
        lock (_turns)
        {
            // sparedHead: an entry merging that head is left alone (a removal older than that head is not its end, #1407).
            if (!_active.Contains(code) && state.Merges().FirstOrDefault(m => m.Flight == code) is { State: MergeEntryState.Merging } entry
                && !string.Equals(entry.Head, sparedHead, StringComparison.OrdinalIgnoreCase))
            {
                DropMerge(code, why);
            }
        }
    }

    /// <summary>How long the end of a merge command that died may ask GitHub whether its PR merged all the same.</summary>
    private static readonly TimeSpan UnfinishedLookBudget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// A merge command that ended in something other than an answer (given up, the node stopping, a failure past the queue's own): its
    /// entry is not left waiting, updating, batched or merging with no command behind it. One a green batch already landed ends merged.
    /// A merging one whose merge call went without an answer (<paramref name="answered"/> false: given up, past the call's time budget,
    /// gh not started) may have merged all the same, so GitHub is asked once: merged when its PR reads MERGED, left to the queues' look
    /// while GitHub's merge queue holds it, else dropped with why. One GitHub answered is the landing's, or its queue's, to end.
    /// </summary>
    private async Task EndUnfinishedAsync(string code, Exception ex, bool answered)
    {
        if (TakeLanded(code) is { } batch)
        {
            state.EndMerge(code, MergeEntryState.Merged, $"landed with {batch}; its merge command ended before the flight landed");
            return;
        }
        var why = ex is OperationCanceledException ? "its merge command was given up before it merged: merge again" : $"its merge command failed: {ex.Message}";
        switch (state.Merges().FirstOrDefault(m => m.Flight == code))
        {
            case { State: MergeEntryState.Waiting or MergeEntryState.Updating or MergeEntryState.Batched }:
                DropMerge(code, why);
                break;
            case { State: MergeEntryState.Merging } merging when !answered:
                switch (await MergingNowAsync(merging))
                {
                    case MergingNow.Merged:
                        state.EndMerge(code, MergeEntryState.Merged, "merged on GitHub; its merge command ended before GitHub answered");
                        break;
                    case MergingNow.Queued:
                        // GitHub's merge queue holds it: the queues' look ends it when the queue lets it go, the landing when it merges.
                        break;
                    default:
                        DropMerge(code, ex is OperationCanceledException ? "its merge command was given up before GitHub answered: merge again" : $"its merge command failed before GitHub answered: {ex.Message}");
                        break;
                }
                break;
        }
    }

    private enum MergingNow
    {
        Unknown,
        Merged,
        Queued,
    }

    // What GitHub says of a merging entry's PR now: merged, in its base's merge queue, or neither (no answer within the budget
    // included). Its own token: the command's may be the one cancelled.
    private async Task<MergingNow> MergingNowAsync(MergeRow entry)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == entry.Flight) is not { } flight || entry.Pr is not { } number)
        {
            return MergingNow.Unknown;
        }
        using var budget = new CancellationTokenSource(UnfinishedLookBudget);
        try
        {
            var pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, budget.Token);
            if (pr is null || pr.Number != number)
            {
                return MergingNow.Unknown;
            }
            if (pr.State == "MERGED")
            {
                return MergingNow.Merged;
            }
            return pr.State == "OPEN" && await github.MergeQueueAsync(flight.RepoPath, number, budget.Token) is { State: "OPEN", Queued: true } ? MergingNow.Queued : MergingNow.Unknown;
        }
        catch (Exception look) when (look is FlightException or OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // No answer: the entry is dropped, and the landing ends it merged should the PR turn out merged after all.
            return MergingNow.Unknown;
        }
    }

    /// <summary>
    /// Waits, without the lock, for the entry's turn in its repo: none of its repo's other entries under way is being updated or
    /// merged, and none that joined before it is still waiting. Takes the turn (the entry is then taken, stored as updating: the PR is looked at, and no update is claimed) in the same step.
    /// </summary>
    private async Task WaitTurnAsync(string code, string repo, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            lock (_turns)
            {
                // A batch that landed this entry with the base's direct push has merged it: nothing is left to take a turn for.
                if (_landedInBatch.ContainsKey(code))
                {
                    return;
                }
                var mine = state.Merges().FirstOrDefault(m => m.Flight == code);
                var others = state.Merges().Where(m => m.Repo == repo && m.Flight != code && m.Open && _active.Contains(m.Flight)).ToList();
                // A batch waiting on its CI holds the repo's turn as a merge does: its entries are Batched until it ends.
                var running = others.Any(m => m.State is MergeEntryState.Updating or MergeEntryState.Merging or MergeEntryState.Batched);
                var ahead = mine is not null && others.Any(m => m.State == MergeEntryState.Waiting && (m.AddedAt, m.Flight).CompareTo((mine.AddedAt, mine.Flight)) < 0);
                if (!running && !ahead)
                {
                    SetEntry(code, MergeEntryState.Updating, "taken from the queue: the PR is looked at, then merged");
                    return;
                }
                changed = _turnChanged.Task;
            }
            await changed.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// With <c>merge-batch</c> on, an entry that has just taken its repo's turn looks for fellows: the repo's other waiting entries
    /// into the same base branch that are ready (a passed review at their head, and every gate a single merge applies: see
    /// <see cref="ReadyForBatchAsync"/>) and not batched before. A batch lands by the node's own plain push of the base, so it forms
    /// only where the repo would take that (pilot #395): every entry merged by <c>merge</c>, no merge queue on the base, and no branch
    /// protection or rule on it. With two or more ready (this one among them) the batch branch is built, pushed and its CI awaited
    /// once (<see cref="MergeBatcher"/>). Landed with the base's push, each entry is merged (<see cref="TakeLanded"/>); else every
    /// entry goes back to waiting and is merged one at a time, as it would be with batching off.
    /// </summary>
    private async Task BatchAsync(string code, string repo, CancellationToken cancellationToken)
    {
        if (_batchCold.TryGetValue(repo, out var cold) && time.GetUtcNow() < cold)
        {
            return;
        }
        if (state.Merges().FirstOrDefault(m => m.Flight == code) is not { Pr: { } leaderPr, Method: BatchMethod }
            || state.Flights().FirstOrDefault(f => f.Code == code) is not { } leader)
        {
            return;
        }
        var baseBranch = BaseBranch(leader);
        var candidates = new List<(MergeRow Entry, FlightRow Flight)>();
        foreach (var entry in state.Merges().Where(m => m.Repo == repo && m.Open && m.Pr is not null && (m.Flight == code || m.State == MergeEntryState.Waiting))
            .OrderBy(m => m.AddedAt).ThenBy(m => m.Flight, StringComparer.Ordinal).ToList())
        {
            bool taken;
            lock (_turns)
            {
                taken = entry.Flight != code && !_active.Contains(entry.Flight);
            }
            if (taken || _batchTried.ContainsKey(entry.Flight) || entry.Method != BatchMethod
                || state.Flights().FirstOrDefault(f => f.Code == entry.Flight) is not { State: FlightState.Flying, Review: { State: ReviewState.Passed, ReviewedHead: { Length: > 0 } reviewed } } flight
                || !(entry.Head.StartsWith(reviewed, StringComparison.OrdinalIgnoreCase) || reviewed.StartsWith(entry.Head, StringComparison.OrdinalIgnoreCase))
                || BaseBranch(flight) != baseBranch)
            {
                continue;
            }
            candidates.Add((entry, flight));
        }
        if (candidates.Count < 2 || candidates.All(r => r.Entry.Flight != code))
        {
            return;
        }
        // Asked of GitHub only once a batch could form: a base with a merge queue lands through that queue (its own batching is the
        // ruleset's group size), and a protected one is never pushed to by the node. An answer GitHub would not give counts as protected.
        if (await github.MergeQueueAsync(leader.RepoPath, leaderPr, cancellationToken) is not null
            || !await github.BranchUnprotectedAsync(leader.RepoPath, baseBranch, cancellationToken))
        {
            return;
        }
        var ready = new List<(MergeRow Entry, FlightRow Flight, string Head)>();
        foreach (var (entry, flight) in candidates)
        {
            if (await ReadyForBatchAsync(entry, flight, cancellationToken) is { } head)
            {
                ready.Add((entry, flight, head));
            }
        }
        // The reads above took time: an entry whose command was given up meanwhile is no member (#492).
        ready = [.. ready.Where(r => IsMerging(r.Entry.Flight))];
        if (ready.Count < 2 || ready.All(r => r.Entry.Flight != code))
        {
            return;
        }
        foreach (var (entry, _, _) in ready)
        {
            _batchTried[entry.Flight] = true;
        }
        BatchResult result;
        try
        {
            var members = ready.SelectMany(r => r.Entry.Pr is { } readyPr ? new[] { new BatchEntry(r.Entry.Flight, readyPr, r.Head) } : []).ToList();
            foreach (var member in members)
            {
                SetEntry(member.Flight, MergeEntryState.Batched, $"in a batch of {members.Count} PRs: its CI runs once for them");
            }
            // The batch takes the branch the PRs go into (origin/main is main): the batcher names the remote itself.
            result = await Batcher.RunAsync(repo, leader.RepoPath, baseBranch, members, cancellationToken, RecheckBatchAsync);
        }
        catch (FlightException ex)
        {
            result = new BatchResult("pilot/batch", [], [], false, false, ex.Message);
        }
        catch (Exception ex)
        {
            // Given up (the leader's command cancelled, the node stopping) or failed outright: no member stays Batched, each waiting
            // on the others for good. The others wait for their turn again and the leader's command ends its own entry.
            foreach (var (entry, _, _) in ready)
            {
                SetEntry(entry.Flight, entry.Flight == code ? MergeEntryState.Updating : MergeEntryState.Waiting,
                    $"its batch ended unfinished ({(ex is OperationCanceledException ? "given up" : ex.Message)}): merged one at a time");
            }
            Signal();
            throw;
        }
        if (result.NeverStarted)
        {
            _batchCold[repo] = time.GetUtcNow() + BatchColdFor;
        }
        foreach (var (entry, _, _) in ready)
        {
            var left = result.LeftOut.FirstOrDefault(l => l.Flight == entry.Flight).Why;
            bool driven;
            lock (_turns)
            {
                driven = _active.Contains(entry.Flight);
            }
            if (!driven)
            {
                // Its command was given up while the batch ran, which ended its entry: nothing is left to hand it.
                continue;
            }
            if (result.Landed && result.Included.Contains(entry.Flight))
            {
                _landedInBatch[entry.Flight] = result.Branch;
                SetEntry(entry.Flight, MergeEntryState.Batched, $"landed with {result.Branch}: its CI passed once for the batch");
            }
            else
            {
                var back = entry.Flight == code ? MergeEntryState.Updating : MergeEntryState.Waiting;
                SetEntry(entry.Flight, back, left is not null ? $"left out of {result.Branch}: {left}; merged one at a time"
                    : result.Green ? $"{result.Branch} was green but did not land ({result.Why})"
                    : $"{result.Branch} did not pass ({result.Why}): merged one at a time{(result.NeverStarted ? $"; {repo} is not batched again for {BatchColdFor.TotalMinutes:0} min" : "")}");
            }
        }
        Signal();
    }

    /// <summary>
    /// Each member of a green batch looked at again just before the base is pushed (#492): its merge command still under way, and its PR open
    /// at the head merged into the batch. The first one that is not says why, and nothing is pushed; null when every one holds.
    /// </summary>
    private async Task<string?> RecheckBatchAsync(IReadOnlyList<BatchEntry> members, CancellationToken cancellationToken)
    {
        foreach (var member in members)
        {
            if (!IsMerging(member.Flight))
            {
                return $"{member.Flight}'s merge was given up while the batch's CI ran";
            }
            if (state.Flights().FirstOrDefault(f => f.Code == member.Flight) is not { } flight)
            {
                return $"{member.Flight} is no longer a flight of this node";
            }
            var pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
            if (pr is null || !string.Equals(pr.State, "OPEN", StringComparison.OrdinalIgnoreCase))
            {
                return $"{member.Flight}'s PR #{member.Pr} is {(pr is null ? "gone" : pr.State.ToLowerInvariant())}";
            }
            if (!string.Equals(pr.Head, member.Head, StringComparison.OrdinalIgnoreCase))
            {
                return $"{member.Flight}'s PR #{member.Pr} moved from {CommitRefs.Short(member.Head)} to {CommitRefs.Short(pr.Head)} while the batch's CI ran";
            }
        }
        return null;
    }

    /// <summary>The only merge method a batch lands by: the base's push of the batch head shows each PR merged by a merge commit.</summary>
    private const string BatchMethod = "merge";

    /// <summary>
    /// The PR's whole head when <paramref name="entry"/> may join a batch: every gate a single merge applies passes
    /// (<see cref="LookAtPrAsync"/>: open, at the entry's head with nothing in the plane past it, not conflicting or behind; its checks
    /// green; and GitHub not saying changes requested, blocked, queued, behind or a required check still to come). Null when one does not.
    /// </summary>
    private async Task<string?> ReadyForBatchAsync(MergeRow entry, FlightRow flight, CancellationToken cancellationToken)
    {
        if (entry.Pr is not { } prNumber)
        {
            return null;
        }
        PullRequest pr;
        try
        {
            pr = await LookAtPrAsync(flight, entry.Head, cancellationToken);
        }
        catch (FlightException)
        {
            return null;
        }
        if ((await github.ChecksSummaryAsync(flight.RepoPath, prNumber, cancellationToken))?.Status != ChoiceStatus.Passing)
        {
            return null;
        }
        return await github.MergeStateAsync(flight.RepoPath, entry.Pr.Value, cancellationToken) is { Kind: MergeKinds.ChangesRequested or MergeKinds.Blocked or MergeKinds.Queued or MergeKinds.Behind or MergeKinds.Conflicts }
            or { AwaitsCheck: true }
            ? null
            : pr.Head;
    }

    /// <summary>The batch a green batch landed the flight with; the entry's command takes it as the flight's merge. Null when none did.</summary>
    private string? TakeLanded(string code) => _landedInBatch.TryRemove(code, out var batch) ? batch : null;

    /// <summary>
    /// What the node does of its own with the queue at each look: an entry nothing drives any more ends (<see cref="EndLeftMerges"/>);
    /// an entry waiting for a fresh review is merged once the review has passed at its head (it goes through the queue again), dropped
    /// when the review asks for changes, and one whose flight is gone leaves. Entries of a command under way are that command's, and one
    /// whose repo's turn is held is asked at a later look rather than waited on here.
    /// </summary>
    public async Task LookAtMergesAsync(CancellationToken cancellationToken)
    {
        // The node's own requeue is an outward step: it waits while a reboot request stands (#916).
        if (Gate.Reboot?.Stands == true)
        {
            return;
        }
        EndLeftMerges("no merge command drives it any more (given up, or the node went away): merge again");
        foreach (var entry in state.Merges().Where(m => m is { Open: true, State: MergeEntryState.Checks, AwaitsReview: true }))
        {
            bool busy;
            lock (_turns)
            {
                busy = _active.Contains(entry.Flight);
            }
            if (busy)
            {
                continue;
            }
            if (state.Flights().FirstOrDefault(f => f.Code == entry.Flight) is not { State: FlightState.Flying } flight)
            {
                DropMerge(entry.Flight, "the flight is no longer flying");
                continue;
            }
            switch (flight.Review)
            {
                case { State: ReviewState.Changes }:
                    DropMerge(entry.Flight, "its review asks for changes");
                    break;
                case { State: ReviewState.Passed, ReviewedHead: { Length: > 0 } reviewed } when flight.PullRequest is not null:
                    // Another merge of its repo holds the turn: the look goes on, and this one is asked at a later look.
                    if (TurnHeld(entry.Repo))
                    {
                        break;
                    }
                    // GitHub still shows the head before the update: the entry waits for it to show the head the review carried to.
                    if (await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken) is not { } shown || !shown.Head.StartsWith(reviewed, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    await RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = Verbs.FlightTarget(flight.Code), Args = [reviewed, entry.Method], Who = "node" }, cancellationToken).ToEndAsync(cancellationToken);
                    break;
            }
        }
    }
}
