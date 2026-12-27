using Microsoft.Extensions.Hosting;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The latest PR read of each machine of the fleet (<see cref="IFleetPeer.InFleet"/>), kept as it changes (#834): one event stream per peer, its snapshot's row and then each
/// <see cref="PullRequestsChangedEvent"/>'s, so <see cref="PullRequestWatch"/> takes it without asking the peer at read time. A stream that
/// drops is opened again after a backoff that doubles while the peer stays away (a laptop that is off was tried every 30 s all day,
/// 2026-11-12); a peer whose stream has been down past one pace is forgotten and not asked at read time either (<see cref="IsDown"/>):
/// the watch reads its repos itself until the stream is up again.
/// </summary>
/// <param name="fleet">The fleet, looked at each <see cref="Rescan"/> so a machine that joins it later is followed.</param>
/// <param name="time">The clock: backoffs, rescans and ageing run on it.</param>
/// <param name="isAway">Whether a peer is away (PIL1312): no stream is opened for it, and one running is stopped; the next rescan after it answers opens it again.</param>
/// <param name="pace">How long a peer's row outlives its stream; the watch's pace. Unset, <see cref="Fallback"/>.</param>
public sealed class PeerPullRequests(Func<IFleet?> fleet, TimeProvider time, Func<TimeSpan>? pace = null, Func<string, bool>? isAway = null) : BackgroundService
{
    /// <summary>The pace when none is given.</summary>
    public static readonly TimeSpan Fallback = TimeSpan.FromMinutes(1);

    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>How often the fleet is looked at for a peer to follow or let go.</summary>
    public TimeSpan Rescan { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The first wait before a dropped stream is opened again; it doubles up to <see cref="MaxBackoff"/> and starts over once a row arrives.</summary>
    public TimeSpan Backoff { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between two tries of a peer that stays away: a node that is switched off is not a thing to poll.</summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Raised after a peer's row is kept, its stream is found down, or an away peer's stream is let go.</summary>
    public event Action? Changed;

    private sealed class Kept
    {
        public PullRequestsRow? Row;

        public DateTimeOffset? DownSince;

        public CancellationTokenSource? Stop;

        // What was held for the peer when its stream was opened (IFleetPeer.HeldAs).
        public string? HeldAs;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Kept> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> _runs = [];

    /// <summary>The peer's latest row, or null when none is held or its stream has been down past one pace.</summary>
    public PullRequestsRow? RowOf(string name)
    {
        lock (_gate)
        {
            if (!_peers.TryGetValue(name, out var kept) || kept.Row is null)
            {
                return null;
            }
            if (kept.DownSince is { } since && time.GetUtcNow() - since > (pace?.Invoke() ?? Fallback))
            {
                kept.Row = null;
                return null;
            }
            return kept.Row;
        }
    }

    /// <summary>
    /// Whether the peer's stream has been down past one pace: this cache is already trying it, on its backoff, so nothing else
    /// asks it meanwhile. False for a peer not followed, and while its stream is up or only just dropped.
    /// </summary>
    public bool IsDown(string name)
    {
        lock (_gate)
        {
            return _peers.TryGetValue(name, out var kept) && kept.DownSince is { } since && time.GetUtcNow() - since > (pace?.Invoke() ?? Fallback);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                Follow(stopping);
                await Task.Delay(Rescan, time, stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        finally
        {
            Task[] runs;
            lock (_gate)
            {
                foreach (var kept in _peers.Values)
                {
                    StopQuietly(kept.Stop);
                }
                runs = [.. _runs];
            }
            await Task.WhenAll(runs).ConfigureAwait(false);
        }
    }

    // Whether a stream is kept for the peer. Internal so a test can ask right after Follow, which records it before it returns; a run starts later, on a pool thread.
    internal bool Follows(string name)
    {
        lock (_gate)
        {
            return _peers.ContainsKey(name);
        }
    }

    // A run that has ended disposes its token source; stopping one that is already gone is no error.
    internal static void StopQuietly(CancellationTokenSource? stop)
    {
        try
        {
            stop?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // A stream for each machine of the fleet not followed yet; one no longer in it is let go. Of a peer outside it no list is taken, so none is followed.
    // Internal so a test can run one rescan without waiting for the timer.
    internal void Follow(CancellationToken stopping)
    {
        var peers = fleet()?.Peers().Where(p => p.InFleet).ToList() ?? [];
        // Asked before the gate is taken: isAway may say the peer went away, which raises a card under the node state's lock.
        var away = peers.Where(p => isAway?.Invoke(p.Name) == true).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stopped = false;
        lock (_gate)
        {
            foreach (var gone in _peers.Where(kv => !peers.Any(p => string.Equals(p.Name, kv.Key, StringComparison.OrdinalIgnoreCase))).ToList())
            {
                StopQuietly(gone.Value.Stop);
                _peers.Remove(gone.Key);
            }
            foreach (var peer in peers)
            {
                if (away.Contains(peer.Name))
                {
                    if (_peers.Remove(peer.Name, out var gone))
                    {
                        StopQuietly(gone.Stop);
                        stopped = true;
                    }
                    continue;
                }
                if (_peers.TryGetValue(peer.Name, out var followed))
                {
                    if (followed.HeldAs == peer.HeldAs)
                    {
                        continue;
                    }
                    // Connected or paired anew: the stream that is open was opened the old way, so it goes, and one is opened on the peer as it is now.
                    StopQuietly(followed.Stop);
                    stopped = true;
                }
                var kept = new Kept { Stop = CancellationTokenSource.CreateLinkedTokenSource(stopping), HeldAs = peer.HeldAs };
                _peers[peer.Name] = kept;
                var token = kept.Stop.Token;
                var stop = kept.Stop;
                Task? run = null;
                // Added under the gate the run takes to remove itself, so a run that ends at once is still pruned; its token source is disposed with it.
                run = Task.Run(async () =>
                {
                    try
                    {
                        await KeepAsync(peer, kept, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            if (run is not null)
                            {
                                _runs.Remove(run);
                            }
                        }
                        stop.Dispose();
                    }
                }, CancellationToken.None);
                _runs.Add(run);
            }
        }
        if (stopped)
        {
            // An away or newly held peer's row went with its stream.
            Changed?.Invoke();
        }
    }

    private async Task KeepAsync(IFleetPeer peer, Kept kept, CancellationToken stopping)
    {
        var wait = Backoff;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await foreach (var row in peer.PullRequestsAsync(stopping).ConfigureAwait(false))
                {
                    lock (_gate)
                    {
                        kept.Row = row;
                        kept.DownSince = null;
                    }
                    wait = Backoff;
                    Changed?.Invoke();
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (PeerAwayException)
            {
                // Skipped, not failed: the peer is away, and Follow lets this stream go at the next rescan.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await Error.WriteLineAsync($"peer pull requests: {peer.Name}'s stream failed, opening it again in {(wait.TotalSeconds < 120 ? $"{wait.TotalSeconds:0} s" : $"{wait.TotalMinutes:0} min")}: {ex.Message}").ConfigureAwait(false);
            }
            lock (_gate)
            {
                kept.DownSince ??= time.GetUtcNow();
            }
            // The backoff timer is set before the change is said, so a listener that sees the stream down sees the wait begun.
            var backoff = Task.Delay(wait, time, stopping);
            Changed?.Invoke();
            try
            {
                await backoff.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, MaxBackoff.Ticks));
        }
    }
}
