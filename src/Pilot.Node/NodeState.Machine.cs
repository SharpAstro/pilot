using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public sealed partial class NodeState
{
    private DateTimeOffset? _usageWrittenAt;

    /// <summary>When the held figures were last written, rewrites that changed nothing included (<see cref="UsageRow.ReadAt"/> is when they last changed); null before any.</summary>
    public DateTimeOffset? UsageWrittenAt()
    {
        lock (_gate)
        {
            return _usage is { } u ? (_usageWrittenAt is { } w && w > u.ReadAt ? w : u.ReadAt) : null;
        }
    }

    /// <summary>
    /// The account's usage as last read and when those figures were last written (<see cref="UsageWrittenAt"/>), in one read under one lock,
    /// so a write between two calls cannot pair one write's figures with another's time (#1145).
    /// </summary>
    public (UsageRow? Usage, DateTimeOffset? WrittenAt) UsageAndWrittenAt()
    {
        lock (_gate)
        {
            return (WithHold(_usage), _usage is { } u ? (_usageWrittenAt is { } w && w > u.ReadAt ? w : u.ReadAt) : null);
        }
    }

    private readonly List<FiveHourReading> _fiveHourReadings = [];
    private string? _readingsAccount;

    /// <summary>How long the 5-hour window's readings are kept (in memory, and in the data folder across a restart, #1459), for the start gate's burn rate.</summary>
    public static readonly TimeSpan ReadingsKept = TimeSpan.FromMinutes(30);

    private FiveHourReadingsFile? _readingsFile;

    /// <summary>The file the readings are kept in, set by <see cref="KeepReadingsIn"/>; null (the default) keeps them in memory only. It is on no stored or wire type.</summary>
    public FiveHourReadingsFile? ReadingsFile => _readingsFile;

    /// <summary>
    /// Keeps the readings in <paramref name="file"/> from now on and seeds them from it, once (called by the node's wiring at start): rows older
    /// than <see cref="ReadingsKept"/>, from the future, of a passed window or of another account than the held usage's are dropped.
    /// </summary>
    public void KeepReadingsIn(FiveHourReadingsFile file)
    {
        _readingsFile = file;
        var (account, rows) = file.Read();
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var held = _usage?.Account?.Email;
            if (held is not null && account is not null && !string.Equals(held, account, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _readingsAccount ??= account;
            // Oldest first, as RecordFiveHour keeps them; a reading the held usage already added is not doubled.
            var merged = _fiveHourReadings
                .Concat(rows.Where(r => r.At >= now - ReadingsKept && r.At <= now && r.ResetsAt > now))
                .GroupBy(r => r.At).Select(g => g.First())
                .OrderBy(r => r.At)
                .ToArray();
            _fiveHourReadings.Clear();
            _fiveHourReadings.AddRange(merged);
        }
    }

    // Under the lock. Returns true when the account or the readings changed, so the caller writes the file after releasing the lock.
    private bool RecordFiveHour(UsageRow usage)
    {
        var changed = false;
        if (usage.Account?.Email is { } email)
        {
            if (_readingsAccount is not null && !string.Equals(_readingsAccount, email, StringComparison.OrdinalIgnoreCase))
            {
                changed = _fiveHourReadings.Count > 0;
                _fiveHourReadings.Clear();
            }
            changed |= !string.Equals(_readingsAccount, email, StringComparison.Ordinal);
            _readingsAccount = email;
        }
        if (usage.FiveHour is not { ResetsAt: { } resets } window)
        {
            return changed;
        }
        if (_fiveHourReadings.Count > 0 && usage.ReadAt <= _fiveHourReadings[^1].At)
        {
            return changed;
        }
        _fiveHourReadings.Add(new FiveHourReading(usage.ReadAt, window.UsedPercent, resets));
        _fiveHourReadings.RemoveAll(r => r.At < usage.ReadAt - ReadingsKept);
        return true;
    }

    /// <summary>The 5-hour window's recent readings, oldest first, in one read under the lock (kept in the data folder across a restart, #1459).</summary>
    public IReadOnlyList<FiveHourReading> FiveHourReadings()
    {
        lock (_gate)
        {
            return [.. _fiveHourReadings];
        }
    }

    /// <summary>The account's usage as last read; null before any.</summary>
    public UsageRow? Usage()
    {
        lock (_gate)
        {
            return WithHold(_usage);
        }
    }

    /// <summary>
    /// Puts the usage read, merged with the held figures so a stale writer never wins (<see cref="UsageRow.Newest"/>),
    /// when the figures changed, or when the same ones were written again 10 minutes after those held: a status line
    /// rewrites them each minute, and a delta for each would fill the journal with nothing.
    /// </summary>
    public void PutUsage(UsageRow read, bool authoritative = false)
    {
        (string? Account, FiveHourReading[] Rows)? pending;
        lock (_gate)
        {
            pending = PutUsageLocked(read, authoritative);
        }
        // The file is written outside the lock: no file I/O runs under _gate.
        if (pending is { } p)
        {
            _readingsFile?.Save(p.Account, p.Rows);
        }
        // The week's share is part of a cost line (#955): the open cards are read again, written only where their text moved.
        RefreshChoiceCosts();
    }

    private (string? Account, FiveHourReading[] Rows)? PutUsageLocked(UsageRow read, bool authoritative)
    {
        var usage = authoritative ? UsageRow.Replace(_usage, read) : UsageRow.Newest(_usage, read);
        (string? Account, FiveHourReading[] Rows)? pending = RecordFiveHour(usage) && _readingsFile is not null ? (_readingsAccount, [.. _fiveHourReadings]) : null;
        if (_usage is { } held && held.Account == usage.Account && held.FiveHour == usage.FiveHour && held.SevenDay == usage.SevenDay && held.Source == usage.Source
            && held.LoginChangedAt == usage.LoginChangedAt && usage.ReadAt - held.ReadAt < TimeSpan.FromMinutes(10))
        {
            // Not journalled, but the write itself is remembered: a limit seen after the first write is ended by a rewrite (#1141).
            if (_usageWrittenAt is not { } w || usage.ReadAt > w)
            {
                _usageWrittenAt = usage.ReadAt;
            }
            return pending;
        }
        _usageWrittenAt = null;
        Publish(new UsageChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Usage = HoldOn(usage) });
        return pending;
    }

    /// <summary>
    /// Records when the login changed, or when a person lifted a usage limit that did not hold (#1123), on the stored usage so that a
    /// restart keeps it. An earlier time than the one held changes nothing.
    /// </summary>
    public void PutLoginChanged(DateTimeOffset at)
    {
        lock (_gate)
        {
            if (_usage?.LoginChangedAt is { } held && held >= at)
            {
                return;
            }
            var usage = (_usage ?? new UsageRow { ReadAt = at }) with { LoginChangedAt = at };
            Publish(new UsageChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Usage = HoldOn(usage) });
        }
    }

    /// <summary>
    /// Says the hold in force now (an open usage limit, else the start gate's 5-hour hold at one fixed limit); the node wires it. It is read
    /// outside the state's lock, by <see cref="RefreshHold"/>, and never stored: a node that restarts has no hold until it works one out.
    /// </summary>
    public Func<HoldRow?>? HoldSource { get; set; }

    private HoldRow? _hold;

    /// <summary>The usage as clients see it: the held figures with the hold worked out live when a <see cref="HoldSource"/> is wired.</summary>
    private UsageRow? WithHold(UsageRow? usage) => usage is null ? null : HoldOn(usage);

    private UsageRow HoldOn(UsageRow usage) => HoldSource is null ? usage : usage with { Hold = _hold };

    /// <summary>
    /// Works the hold out again and publishes the usage when it changed. Asked when a limit opens or ends, by <c>UsageReader.Read</c> after every read and by the start gate;
    /// the same state gives the same hold whoever asks, so it neither changes nor publishes for a different caller's limit.
    /// </summary>
    public void RefreshHold()
    {
        if (HoldSource is not { } source)
        {
            return;
        }
        var hold = source();
        lock (_gate)
        {
            if (_hold == hold)
            {
                return;
            }
            _hold = hold;
            var usage = HoldOn(_usage ?? new UsageRow { ReadAt = _time.GetUtcNow() });
            Publish(new UsageChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Usage = usage });
        }
    }

    /// <summary>The machine as last sampled; null before any.</summary>
    public MachineRow? Machine()
    {
        lock (_gate)
        {
            return _machine;
        }
    }

    /// <summary>The admission as last put; null before any.</summary>
    public AdmissionRow? Admission()
    {
        lock (_gate)
        {
            return _admission;
        }
    }

    /// <summary>The follow-up issue counts as last read; null before any.</summary>
    public FollowUpsRow? FollowUps()
    {
        lock (_gate)
        {
            return _followUps;
        }
    }

    /// <summary>Puts the follow-up counts when they differ from the held ones (the read time aside), so a sweep that finds the same counts adds no delta.</summary>
    public void PutFollowUps(FollowUpsRow row)
    {
        lock (_gate)
        {
            if (_followUps is { } held && held.Repos.SequenceEqual(row.Repos))
            {
                return;
            }
            Publish(new FollowUpsChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), FollowUps = row });
        }
    }

    /// <summary>Puts the admission when it differs from the one held, so a sweep that finds the same count adds no delta.</summary>
    public void PutAdmission(AdmissionRow row)
    {
        lock (_gate)
        {
            // Nothing held and nothing to say (no session counted, no priority flight, no peer left out, no idle session waiting on a person or a job):
            // a node that has just started and swept adds no event, so a client's first snapshot is the same as before the sweep ran at start. A node
            // whose only sessions are waiting ones has something to say (the "not counted" line is for exactly that case), so it is published.
            if (_admission is null && row.OpusCount == 0 && row.Counted.Length == 0 && row.Priority.Length == 0 && row.PeersNotCounted is null
                && row.WaitingOnPerson.Length == 0 && row.PeersAway.Length == 0 && row.PeerWaiters.Length == 0)
            {
                return;
            }
            // Who waits is compared as written, like who is counted: the count staying put while a worker's job ends or a session asks a card is a change.
            if (_admission is { } held && held.OpusCount == row.OpusCount && held.OpusCap == row.OpusCap && held.OneFlightPerRepo == row.OneFlightPerRepo
                && held.PeersNotCounted == row.PeersNotCounted && held.Counted.SequenceEqual(row.Counted) && held.Priority.SequenceEqual(row.Priority)
                && held.WaitingOnPerson.SequenceEqual(row.WaitingOnPerson) && held.PeersAway.SequenceEqual(row.PeersAway)
                && held.PeerWaiters.SequenceEqual(row.PeerWaiters))
            {
                return;
            }
            Publish(new AdmissionChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Admission = row });
        }
    }

    /// <summary>Every open PR of the repos pilot works in as last read; null before any.</summary>
    public PullRequestsRow? PullRequests()
    {
        lock (_gate)
        {
            return _pullRequests;
        }
    }

    // Every sample since the last TakeMachineSamples, one too like the held row to publish included; the oldest drop past the cap.
    private readonly List<MachineRow> _untaken = [];
    private const int UntakenCap = 64;

    /// <summary>
    /// The machine samples put since the last call, oldest first. A rule about every sample reads these (pilot #2136): the held row
    /// (<see cref="Machine"/>) skips a sample that differs from it too little to publish. One reader, the job dispatcher.
    /// </summary>
    internal MachineRow[] TakeMachineSamples()
    {
        lock (_gate)
        {
            MachineRow[] taken = [.. _untaken];
            _untaken.Clear();
            return taken;
        }
    }

    /// <summary>
    /// Puts the machine sampled when it changed meaningfully (<see cref="Pilot.Node.Flights.MachineSampler.Differs"/>): a sample every few
    /// seconds would otherwise put a delta for each, and the journal would fill with CPU jitter.
    /// </summary>
    public void PutMachine(MachineRow sampled)
    {
        lock (_gate)
        {
            // The sampler knows no strays: what the stray sweep last said rides on every row, so a sample never wipes it.
            sampled = sampled with { Strays = _strays ?? _machine?.Strays ?? [] };
            if (_untaken.Count == UntakenCap)
            {
                _untaken.RemoveAt(0);
            }
            _untaken.Add(sampled);
            if (_machine is { } held && !Pilot.Node.Flights.MachineSampler.Differs(held, sampled))
            {
                return;
            }
            Publish(new MachineChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Machine = sampled });
        }
    }

    // What the stray sweep last named (pilot #909); null before its first sweep.
    private MachineStray[]? _strays;

    /// <summary>The strays the sweep last named, as the machine row carries them; none before the first sweep.</summary>
    public MachineStray[] Strays()
    {
        lock (_gate)
        {
            return _strays ?? _machine?.Strays ?? [];
        }
    }

    /// <summary>
    /// Puts the strays the sweep named, into the machine row, when they differ from the ones held (compared as written, ages aside: a row
    /// that grew a minute older is no news). Nothing is published before the first machine sample; the next sample carries them.
    /// </summary>
    public void PutStrays(IReadOnlyList<MachineStray> strays)
    {
        lock (_gate)
        {
            var held = _strays ?? _machine?.Strays ?? [];
            _strays = [.. strays];
            if (_machine is not { } machine
                || held.Select(h => (h.Pid, h.StartedAt, h.Reason)).SequenceEqual(_strays.Select(h => (h.Pid, h.StartedAt, h.Reason))))
            {
                return;
            }
            Publish(new MachineChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Machine = machine with { Strays = _strays } });
        }
    }

    // Compared as written, read times aside: a status holds arrays (worktrees, PRs, ideas), which a record compares by reference.
    private static bool SameRepos(ReposRow held, ReposRow read) =>
        held.Repos.Length == read.Repos.Length
        && held.Repos.Zip(read.Repos).All(pair => System.Text.Json.JsonSerializer.Serialize(pair.First with { UpdatedAt = default, GitHubReadAt = null }, PilotJsonContext.Default.RepoStatus)
            == System.Text.Json.JsonSerializer.Serialize(pair.Second with { UpdatedAt = default, GitHubReadAt = null }, PilotJsonContext.Default.RepoStatus));

    /// <summary>What the node last said it is (<see cref="NodeRow"/>); null before any.</summary>
    public NodeRow? Node()
    {
        lock (_gate)
        {
            return _node;
        }
    }

    /// <summary>
    /// Puts what the node says it is when it differs meaningfully (<see cref="NodeRow.Differs"/>): the watchtower's clock-driven
    /// figures alone would otherwise put a delta each tick and fill the journal.
    /// </summary>
    public void PutNode(NodeRow said)
    {
        lock (_gate)
        {
            if (_node is { } held && !NodeRow.Differs(held, said))
            {
                return;
            }
            Publish(new NodeChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Row = said });
        }
    }

    /// <summary>
    /// Puts the PRs read, when they differ from those held, or when the held read is 2 minutes old: a read every minute that finds
    /// nothing new would fill the journal with a row of every PR, yet a client dates the row by its read and marks one over 5
    /// minutes old stale, so the read time is renewed well within that. The per-repo read stamps are what a peer takes a read by (#834),
    /// so a read that only renews them is kept in the state at once, which is what a peer asks for, and is put on the stream when a
    /// client is attached to hear it (a peer following this node is one); with none, the journal gets no delta for it.
    /// A PR it lists as open whose review left the state (#2280) has it back first, so nobody sees the PR open and its review gone.
    /// </summary>
    public void PutPullRequests(PullRequestsRow read)
    {
        BringBackReviewsOf(read.PullRequests);
        lock (_gate)
        {
            read = Marked(WithoutForgotten(read));
            if (_pullRequests is { } held && held.Orgs.SequenceEqual(read.Orgs) && held.Errors.SequenceEqual(read.Errors) && held.Note == read.Note
                && held.PullRequests.SequenceEqual(read.PullRequests) && held.Closed.SequenceEqual(read.Closed) && read.ReadAt - held.ReadAt < TimeSpan.FromMinutes(2))
            {
                if (StampsRenewed(held, read))
                {
                    if (_sinks.Count > 0)
                    {
                        Publish(new PullRequestsChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Row = read });
                    }
                    else
                    {
                        _pullRequests = read;
                    }
                }
                return;
            }
            Publish(new PullRequestsChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Row = read });
        }
    }

    /// <summary>How long a PR the node saw merge stays out of every PR row put (a lagging search or a peer's older row may still list it).</summary>
    public static readonly TimeSpan MergedForgetWindow = TimeSpan.FromMinutes(10);

    private readonly List<(string Repo, int Number, DateTimeOffset At, string? Head, string? Url, string? FullRepo)> _forgotten = [];

    private static bool SameRepo(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // A flight names its repo by folder (tianwen), a PR row as owner/name.
        var an = a.Contains('/') ? a[(a.LastIndexOf('/') + 1)..] : a;
        var bn = b.Contains('/') ? b[(b.LastIndexOf('/') + 1)..] : b;
        return (!a.Contains('/') || !b.Contains('/')) && string.Equals(an, bn, StringComparison.OrdinalIgnoreCase);
    }

    // Caller holds the gate. Drops the aged, then the listed PRs the node saw merge.
    private PullRequestsRow WithoutForgotten(PullRequestsRow read)
    {
        var now = _time.GetUtcNow();
        _forgotten.RemoveAll(f => now - f.At >= MergedForgetWindow);
        if (_forgotten.Count == 0)
        {
            return read;
        }
        var kept = read.PullRequests.Where(p => !_forgotten.Any(f => f.Number == p.Number && SameRepo(f.Repo, p.Repo))).ToArray();
        // A merge the node saw stays on the row as merged for the window, in a row whose closed search has not caught up with it yet.
        var closed = read.Closed;
        foreach (var f in _forgotten)
        {
            if (f.Head is null || f.Url is null || f.FullRepo is null)
            {
                continue;
            }
            var listed = closed.Any(c => c.Number == f.Number && SameRepo(f.Repo, c.Repo));
            if (!listed)
            {
                closed = [.. closed, new ClosedPullRequest(f.FullRepo, f.Number, f.Url, f.Head, ClosedPullRequest.Merged, f.At)];
            }
        }
        return kept.Length == read.PullRequests.Length && ReferenceEquals(closed, read.Closed) ? read : read with { PullRequests = kept, Closed = closed };
    }

    /// <summary>
    /// The node saw <paramref name="repo"/>#<paramref name="number"/> merge: it leaves the held PR row at once (published), and for
    /// <see cref="MergedForgetWindow"/> every PR row put is cleared of it and lists it as merged (when the held row had it), so a lagging read never
    /// brings it back as open and the heads file never drops its head. In memory only.
    /// </summary>
    public void ForgetPullRequest(string repo, int number)
    {
        lock (_gate)
        {
            _forgotten.RemoveAll(f => f.Number == number && SameRepo(f.Repo, repo));
            var seen = _pullRequests?.PullRequests.FirstOrDefault(p => p.Number == number && SameRepo(repo, p.Repo));
            _forgotten.Add((repo, number, _time.GetUtcNow(), seen?.Head, seen?.Url, seen?.Repo));
            if (_pullRequests is { } held)
            {
                var row = WithoutForgotten(held);
                if (!ReferenceEquals(row, held))
                {
                    Publish(new PullRequestsChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Row = row });
                }
            }
        }
    }

    // Some repo's read stamp is newer than the held one by more than a few seconds, or the stamps are other repos'.
    private static bool StampsRenewed(PullRequestsRow held, PullRequestsRow read) =>
        read.RepoReads.Length != held.RepoReads.Length
        || read.RepoReads.Any(s => held.RepoReads.FirstOrDefault(h => string.Equals(h.Repo, s.Repo, StringComparison.OrdinalIgnoreCase)) is not { } was
            || s.By != was.By || s.Flying != was.Flying || s.ReadAt - was.ReadAt > StampLag);

    /// <summary>How far a peer may see a repo's read stamp behind the read.</summary>
    public static readonly TimeSpan StampLag = TimeSpan.FromSeconds(5);

    /// <summary>Where every repo the node knows stands as last read, or marked not read yet; null before any.</summary>
    public ReposRow? Repos()
    {
        lock (_gate)
        {
            return _repos;
        }
    }

    /// <summary>
    /// Puts the repos read, when their statuses differ from those held (their own read times aside), or when the held read is 2
    /// minutes old: a read every few minutes that finds nothing new would fill the journal with a row of every repo, yet a
    /// client dates the row by its read, so the read time is renewed well within that. A row whose <see cref="ReposRow.Failing"/> reason differs from
    /// the held one is always put, though a failing read keeps the old read time (#2090); the same failure over the same read is put once.
    /// </summary>
    public void PutRepos(ReposRow read)
    {
        lock (_gate)
        {
            // A node that knows no repos and has said nothing has nothing to say.
            if (_repos is null && read.Repos.Length == 0 && read.Failing is null)
            {
                return;
            }
            if (_repos is { } held && held.Failing?.Why == read.Failing?.Why
                && (read.Failing is not null ? held.ReadAt == read.ReadAt : held.ReadAt is { } heldAt && read.ReadAt is { } readAt && readAt - heldAt < TimeSpan.FromMinutes(2))
                && SameRepos(held, read))
            {
                return;
            }
            Publish(new ReposChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Row = read });
        }
    }
}

/// <summary>One reading of the 5-hour window: when it was read, how much was spent and when it resets.</summary>
public readonly record struct FiveHourReading(DateTimeOffset At, double UsedPercent, DateTimeOffset ResetsAt);
