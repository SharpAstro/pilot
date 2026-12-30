using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Follows each mirror row on the peer that runs its job (pilot #229): a session's <c>pilot run --node X</c> leaves a mirror row here (<see cref="JobRow.Node"/>), and this keeps it
/// as X says its job stands (state, step, counts, end) and wakes its owner once when the job ends there, with the last lines read from X, as the node tells its own jobs
/// (<see cref="JobRunner.TellAsync"/>; the retell applies). One stream of X's job rows is open while any mirror row of X is queued or running, and none otherwise; it is opened at
/// once when a hand-over puts a row (a signal, not a poll) and at start for the rows the store kept, and opened again after a drop on the <see cref="Backoff"/> that doubles. A peer
/// that is away gets no stream. While X does not answer the row's step says since when; past the row's timeout and <see cref="LostMargin"/> since X was last heard the row ends failed
/// and its owner is told, so no worker waits forever. Every wait is on <see cref="TimeProvider"/> and has an end.
/// </summary>
/// <param name="state">The node's state: the mirror rows.</param>
/// <param name="jobs">The runner that puts a mirror row's end and tells its owner.</param>
/// <param name="fleet">The fleet, looked at while a mirror row is open.</param>
/// <param name="time">The clock: backoffs, looks and the lost-touch deadline run on it.</param>
/// <param name="isAway">Whether a peer is away (PIL1312): no stream is opened for it, and one running is stopped.</param>
public sealed class RemoteJobs(NodeState state, JobRunner jobs, Func<IFleet?> fleet, TimeProvider time, Func<string, bool>? isAway = null) : BackgroundService
{
    /// <summary>How long past a row's timeout its peer may stay unheard before the row ends failed: the job's own timeout runs on the peer, and its stop and the stream's resume take a moment.</summary>
    public static readonly TimeSpan LostMargin = TimeSpan.FromMinutes(5);

    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>How often the open rows are looked at for a peer to follow or let go and for one that has stayed silent.</summary>
    public TimeSpan Rescan { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The first wait before a dropped stream is opened again; it doubles up to <see cref="MaxBackoff"/> and starts over once a row arrives.</summary>
    public TimeSpan Backoff { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between two tries of a peer that stays away.</summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(10);

    private sealed class Run(CancellationTokenSource stop, string? heldAs)
    {
        public CancellationTokenSource Stop { get; } = stop;

        // What was held for the peer when its stream was opened (IFleetPeer.HeldAs).
        public string? HeldAs { get; } = heldAs;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Run> _runs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> _tasks = [];
    // When each followed peer last said anything; set when its first open row was seen, so a node that starts with a peer long gone counts from its start.
    private readonly Dictionary<string, DateTimeOffset> _heard = new(StringComparer.OrdinalIgnoreCase);
    // The peers whose stream is delivering now, and those whose stream was found down.
    private readonly HashSet<string> _up = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _down = new(StringComparer.OrdinalIgnoreCase);
    // At most one signal waits: a hand-over (or a test) wakes the look at once.
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    /// <summary>Asks for a look now: a hand-over has put a mirror row.</summary>
    public void Wake() => _wake.Writer.TryWrite(true);

    /// <summary>
    /// A hand-over to <paramref name="peer"/> has put a mirror row. A stream of that peer already open may have delivered the new job's rows (its whole run, for a short one)
    /// before the row was put, and those were dropped, as rows of no mirror; so that stream is let go and the look now opens a fresh one, whose snapshot settles the row
    /// (from the peer's in-play list, or from its history once it has ended).
    /// </summary>
    internal void HandedOver(string peer)
    {
        lock (_gate)
        {
            if (_runs.Remove(peer, out var run))
            {
                StopQuietly(run.Stop);
                _up.Remove(peer);
            }
        }
        Wake();
    }

    /// <summary>What a mirror row's step says while its peer <paramref name="peer"/> has not been heard since <paramref name="since"/>.</summary>
    internal static string SilentStep(string peer, DateTimeOffset since) => $"{peer} not answering since {since.ToLocalTime():HH:mm}";

    private static bool IsSilentStep(JobRow mirror) =>
        mirror is { Node: { } node, Step: { } step } && step.StartsWith($"{node} not answering since ", StringComparison.Ordinal);

    /// <summary>How many peers have a stream open or opening: what a test reads to see that none is held without an open row.</summary>
    internal int Streams
    {
        get
        {
            lock (_gate)
            {
                return _runs.Count;
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        jobs.MirrorHandedOver += HandedOver;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                await LookAsync(stopping).ConfigureAwait(false);
                await WaitAsync(stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        finally
        {
            jobs.MirrorHandedOver -= HandedOver;
            Task[] running;
            lock (_gate)
            {
                foreach (var run in _runs.Values)
                {
                    StopQuietly(run.Stop);
                }
                running = [.. _tasks];
            }
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    // A signal or the rescan, whichever is first; both ends are dropped so neither leaks a timer or a reader.
    private async Task WaitAsync(CancellationToken stopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var woke = _wake.Reader.WaitToReadAsync(linked.Token).AsTask();
        var timer = Task.Delay(Rescan, time, linked.Token);
        await Task.WhenAny(woke, timer).ConfigureAwait(false);
        await linked.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(woke, timer).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        while (_wake.Reader.TryRead(out _))
        {
        }
        stopping.ThrowIfCancellationRequested();
    }

    // A run that has ended disposes its token source; stopping one that is already gone is no error.
    private static void StopQuietly(CancellationTokenSource stop)
    {
        try
        {
            stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static bool IsOpen(JobRow job) => job is { IsMirror: true, EndedAt: null, State: JobState.Queued or JobState.Running };

    /// <summary>
    /// One look: a stream for each peer with an open mirror row and none for a peer without one or that is away, then the silence of every peer that is not delivering judged.
    /// Internal so a test can run one without waiting for the timer.
    /// </summary>
    internal async Task LookAsync(CancellationToken stopping)
    {
        var open = state.Jobs().Where(IsOpen).GroupBy(j => j.Node ?? "", StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var peers = open.Count == 0 ? [] : fleet()?.Peers().ToList() ?? [];
        // Asked before the gate is taken: isAway may say the peer went away, which raises a card under the node state's lock.
        var away = open.Keys.Where(name => isAway?.Invoke(name) == true).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now = time.GetUtcNow();
        lock (_gate)
        {
            foreach (var gone in _runs.Keys.Where(name => !open.ContainsKey(name) || away.Contains(name)).ToList())
            {
                StopQuietly(_runs[gone].Stop);
                _runs.Remove(gone);
                _up.Remove(gone);
                if (!open.ContainsKey(gone))
                {
                    _heard.Remove(gone);
                    _down.Remove(gone);
                }
            }
            foreach (var name in open.Keys)
            {
                _heard.TryAdd(name, now);
                if (away.Contains(name))
                {
                    _down.Add(name);
                    continue;
                }
                var peer = peers.FirstOrDefault(p => p.HasGrant && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
                if (peer is null)
                {
                    // A grant that was let go: nothing to follow it with, and its silence is judged as any other.
                    _down.Add(name);
                    continue;
                }
                // Connected or paired anew: the stream that is open was opened the old way, so it goes, and one is opened on the peer as it is now.
                if (_runs.TryGetValue(name, out var run) && run.HeldAs != peer.HeldAs)
                {
                    StopQuietly(run.Stop);
                    _runs.Remove(name);
                    _up.Remove(name);
                }
                if (!_runs.ContainsKey(name))
                {
                    Start(peer, stopping);
                }
            }
        }
        foreach (var (name, rows) in open)
        {
            await JudgeSilenceAsync(name, rows, stopping).ConfigureAwait(false);
        }
    }

    // Under the gate: the run takes it to remove itself, so one that ends at once is still pruned; its token source is disposed with it.
    private void Start(IFleetPeer peer, CancellationToken stopping)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var run = new Run(stop, peer.HeldAs);
        _runs[peer.Name] = run;
        Task? task = null;
        task = Task.Run(async () =>
        {
            try
            {
                await KeepAsync(peer, run, stop.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    if (task is { } self)
                    {
                        _tasks.Remove(self);
                    }
                    if (_runs.TryGetValue(peer.Name, out var held) && ReferenceEquals(held, run))
                    {
                        _runs.Remove(peer.Name);
                        _up.Remove(peer.Name);
                    }
                }
                stop.Dispose();
            }
        }, CancellationToken.None);
        _tasks.Add(task);
    }

    private async Task KeepAsync(IFleetPeer peer, Run run, CancellationToken stopping)
    {
        var wait = Backoff;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await foreach (var rows in peer.JobsAsync(after: null, stopping).ConfigureAwait(false))
                {
                    lock (_gate)
                    {
                        _heard[peer.Name] = time.GetUtcNow();
                        _up.Add(peer.Name);
                        _down.Remove(peer.Name);
                    }
                    wait = Backoff;
                    await ApplyAsync(peer, rows, stopping).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (PeerAwayException)
            {
                // Skipped, not failed: the peer is away, and the next look lets this stream go.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await Error.WriteLineAsync($"remote jobs: {peer.Name}'s job stream failed, opening it again in {(wait.TotalSeconds < 120 ? $"{wait.TotalSeconds:0} s" : $"{wait.TotalMinutes:0} min")}: {ex.Message}").ConfigureAwait(false);
            }
            lock (_gate)
            {
                _up.Remove(peer.Name);
                _down.Add(peer.Name);
            }
            // The backoff timer is set before the silence is judged, so what judges it sees the wait begun.
            var backoff = Task.Delay(wait, time, stopping);
            try
            {
                var open = state.Jobs().Where(j => IsOpen(j) && string.Equals(j.Node, peer.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                await JudgeSilenceAsync(peer.Name, open, stopping).ConfigureAwait(false);
                await backoff.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    // A peer that is not delivering: its rows say since when, and one past its timeout and the margin since the peer was last heard ends failed, its owner told.
    private async Task JudgeSilenceAsync(string name, List<JobRow> rows, CancellationToken stopping)
    {
        DateTimeOffset since;
        bool silent;
        lock (_gate)
        {
            silent = !_up.Contains(name) && _down.Contains(name);
            since = _heard.TryGetValue(name, out var heard) ? heard : time.GetUtcNow();
        }
        if (!silent)
        {
            return;
        }
        var now = time.GetUtcNow();
        var said = SilentStep(name, since);
        foreach (var row in rows)
        {
            if (now - since > row.Timeout + LostMargin)
            {
                var lost = $"lost touch with {name} since {since.ToLocalTime():HH:mm}";
                await jobs.EndMirrorAsync(row.Id, current => current with { State = JobState.Failed, Error = lost, Step = lost, EndedAt = now }, _ => Task.FromResult<string[]>([]), stopping).ConfigureAwait(false);
            }
            else if (row.Step != said)
            {
                jobs.UpdateMirror(row.Id, current => current with { Step = said });
            }
        }
    }

    // What a peer's job stream said: each row that is a mirror's job moves the mirror; a snapshot also settles the jobs it does not list.
    private async Task ApplyAsync(IFleetPeer peer, PeerJobRows rows, CancellationToken stopping)
    {
        // Only the stream's place moved: nothing to apply.
        if (rows is { Snapshot: false, Rows.Length: 0 })
        {
            return;
        }
        var open = state.Jobs().Where(j => IsOpen(j) && string.Equals(j.Node, peer.Name, StringComparison.OrdinalIgnoreCase) && j.RemoteId is { Length: > 0 }).ToList();
        foreach (var mirror in open)
        {
            if (mirror.RemoteId is not { } remoteId)
            {
                continue;
            }
            if (rows.Rows.FirstOrDefault(r => r.Id == remoteId) is { } there)
            {
                await ApplyRowAsync(peer, mirror.Id, there, stopping).ConfigureAwait(false);
            }
            else if (rows.Snapshot)
            {
                await SettleMissingAsync(peer, mirror, remoteId, stopping).ConfigureAwait(false);
            }
        }
    }

    private async Task ApplyRowAsync(IFleetPeer peer, string id, JobRow there, CancellationToken stopping)
    {
        if (there.EndedAt is not null || there.State is JobState.Succeeded or JobState.Failed or JobState.Cancelled)
        {
            var at = time.GetUtcNow();
            await jobs.EndMirrorAsync(id, current => Merge(current, there, at), ct => peer.JobLastLinesAsync(there.Id, ct), stopping).ConfigureAwait(false);
            // The peer may hold no open row now: the next look lets its stream go.
            Wake();
        }
        else
        {
            jobs.UpdateMirror(id, current => Merge(current, there, time.GetUtcNow()));
        }
    }

    // A job the peer's in-play list does not hold: looked for in its history once, then called lost. A peer that does not answer the history read leaves it for the next snapshot.
    private async Task SettleMissingAsync(IFleetPeer peer, JobRow mirror, string remoteId, CancellationToken stopping)
    {
        JobRow? found;
        try
        {
            found = await peer.FindJobAsync(remoteId, stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or System.Net.WebSockets.WebSocketException)
        {
            await Error.WriteLineAsync($"remote jobs: {peer.Name}'s history was not read for {remoteId}: {ex.Message}").ConfigureAwait(false);
            return;
        }
        if (found is not null)
        {
            await ApplyRowAsync(peer, mirror.Id, found, stopping).ConfigureAwait(false);
            return;
        }
        var at = time.GetUtcNow();
        var gone = $"{remoteId} is no longer on {peer.Name}: it is in neither its in-play list nor its history";
        await jobs.EndMirrorAsync(mirror.Id, current => current with { State = JobState.Failed, Error = gone, Step = gone, EndedAt = at }, _ => Task.FromResult<string[]>([]), stopping).ConfigureAwait(false);
    }

    /// <summary>
    /// The mirror row as its peer says the job stands: state, step, start, end, exit code, error and the test and build counts; the row's own id, node, remote id and owner stay.
    /// A peer that says no step keeps the row's own, except the silence it was marked with while the peer was away: the peer is heard again, so the row says the hand-over.
    /// </summary>
    internal static JobRow Merge(JobRow mirror, JobRow there, DateTimeOffset now)
    {
        var ended = there.EndedAt is not null || there.State is JobState.Succeeded or JobState.Failed or JobState.Cancelled;
        return mirror with
        {
            State = there.State,
            Step = there.Step ?? (IsSilentStep(mirror) && mirror is { Node: { } node, RemoteId: { } remoteId } ? JobRunner.HandedStep(node, remoteId) : mirror.Step),
            StartedAt = there.State == JobState.Queued ? mirror.StartedAt : there.StartedAt,
            EndedAt = ended ? there.EndedAt ?? now : null,
            ExitCode = there.ExitCode,
            Error = there.Error,
            Progress = there.Progress,
            TestsDone = there.TestsDone,
            TestsTotal = there.TestsTotal,
            TestsFailed = there.TestsFailed,
            FirstTestFailed = there.FirstTestFailed,
            BuildErrors = there.BuildErrors,
            FirstBuildError = there.FirstBuildError,
        };
    }
}
