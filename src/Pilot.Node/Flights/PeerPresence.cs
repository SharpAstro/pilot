using System.Globalization;
using System.Net.NetworkInformation;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Which peers have stopped answering (PIL1312). Per peer name: since when it has failed, with no answer between. A peer failing for longer
/// than <c>stale-unreachable-hours</c> is away: every call on it is skipped at once, with no network attempt (<see cref="PresenceFleet"/>) by the loops, until
/// <see cref="PeerProbe"/> gets an answer: it asks on a network change and then every 10 minutes. A command a person waits on (a move by hand, a
/// create-flight route, a follow-up flight) asks an away peer once itself (<see cref="IFleet.PeersAsking"/>) before judging it. The node says so once when a peer goes away and once when it answers again, never on every read.
/// Since when each peer has failed, and whether that was said, is kept over a restart of the node (<see cref="PeerPresenceFile"/>, #2211): a node
/// that restarts about hourly would else forget an away peer, ask it from every loop for another whole bound and say it away again.
/// </summary>
/// <param name="time">The clock the bound runs on.</param>
/// <param name="bound">How long a peer may fail before it is away; read at each ask, so a changed setting counts at once. The node gives it
/// <c>stale-unreachable-hours</c>, the bound after which a flight held on an unreachable node is called stale: one setting for both, since a node
/// silent that long is the same fact either way, and a person who says how long silence is tolerable says it once.</param>
/// <param name="said">Told once per change: the title and the detail of the line; the node raises a Handled card from it.</param>
/// <param name="log">Told one line when a peer goes away, and again when a later failure's error differs from the last one logged (node.log);
/// never on every probe.</param>
/// <param name="file">Where the failing peers are kept: read once here, written when a peer begins failing, is said to be away or answers again,
/// never on every failure. Null keeps them in memory only.</param>
public sealed class PeerPresence(TimeProvider time, Func<TimeSpan> bound, Action<string, string, string>? said = null, Action<string>? log = null, PeerPresenceFile? file = null)
{
    private sealed class Entry
    {
        public DateTimeOffset? FailingSince;

        public DateTimeOffset LastAsked;

        public string? Endpoint;

        public string? LastError;

        public string? LoggedError;

        public bool Announced;

        // Read from the file at the start: it may be a peer the fleet has no more.
        public bool Kept;

        public bool FailedThisRun;
    }

    /// <summary>What the ledger knows of a failing peer.</summary>
    /// <param name="Since">When it first failed, with no answer between.</param>
    /// <param name="LastAsked">When it was last asked and failed.</param>
    /// <param name="Endpoint">The address it was asked at; null when the caller did not say.</param>
    /// <param name="Error">The last error; null when the caller did not say.</param>
    public sealed record PeerFailure(DateTimeOffset Since, DateTimeOffset LastAsked, string? Endpoint, string? Error);

    /// <summary>The peer's failure so far, null when it is not failing.</summary>
    public PeerFailure? FailureOf(string name)
    {
        lock (_gate)
        {
            return _peers.TryGetValue(name, out var entry) && entry.FailingSince is { } since ? new PeerFailure(since, entry.LastAsked, entry.Endpoint, entry.LastError) : null;
        }
    }

    /// <summary>The line the node.log gets for a peer that did not answer.</summary>
    public static string LogLine(string name, string? endpoint, string? error) =>
        $"{name} ({endpoint ?? "no address"}) did not answer: {error ?? "no reason given"}";

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _peers = Load(file);

    // Held over one write of the file, its reading of the ledger included, so a later write never leaves an older set in it.
    private readonly object _writeGate = new();

    /// <summary>Whether the ledger still holds a peer it read from the file.</summary>
    public bool HasKept
    {
        get
        {
            lock (_gate)
            {
                return _peers.Values.Any(e => e.Kept);
            }
        }
    }

    /// <summary>Drops each kept peer that is not in <paramref name="fleet"/> any more and has not failed since the start.</summary>
    /// <param name="fleet">The names of every peer of the fleet.</param>
    public void ForgetKept(IReadOnlyCollection<string> fleet)
    {
        var names = fleet.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dropped = false;
        lock (_gate)
        {
            foreach (var name in _peers.Where(p => p.Value.Kept && !p.Value.FailedThisRun && !names.Contains(p.Key)).Select(p => p.Key).ToArray())
            {
                dropped |= _peers.Remove(name);
            }
        }
        if (dropped)
        {
            Keep();
        }
    }

    private static Dictionary<string, Entry> Load(PeerPresenceFile? file)
    {
        var peers = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var kept in file?.Read() ?? [])
        {
            peers[kept.Name] = new Entry { FailingSince = kept.FailingSince, LastAsked = kept.LastAsked, Endpoint = kept.Endpoint, Announced = kept.Said, Kept = true };
        }
        return peers;
    }

    private void Keep()
    {
        if (file is null)
        {
            return;
        }
        lock (_writeGate)
        {
            KeptPeer[] peers;
            lock (_gate)
            {
                peers = [.. _peers.Where(p => p.Value.FailingSince is not null)
                    .Select(p => new KeptPeer(p.Key, p.Value.FailingSince.GetValueOrDefault(), p.Value.LastAsked, p.Value.Endpoint, p.Value.Announced))
                    .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
            }
            file.Save(peers);
        }
    }

    /// <summary>The peer answered (a refusal is an answer): it is no longer failing, and no longer away.</summary>
    public void Answered(string name)
    {
        string? title = null;
        lock (_gate)
        {
            if (!_peers.TryGetValue(name, out var entry))
            {
                return;
            }
            if (entry.Announced)
            {
                title = $"{name} answers again";
            }
            _peers.Remove(name);
        }
        Keep();
        if (title is not null)
        {
            said?.Invoke(PeerAway.Returned, title, "It is asked again by every read, and its PR stream opens at the next rescan.");
        }
    }

    /// <summary>The peer could not be asked: it has been failing since this first time, until it answers.</summary>
    public void Failed(string name, string? endpoint = null, string? error = null)
    {
        string? line = null;
        var began = false;
        lock (_gate)
        {
            if (!_peers.TryGetValue(name, out var entry))
            {
                _peers[name] = entry = new Entry();
                began = true;
            }
            entry.FailedThisRun = true;
            var now = time.GetUtcNow();
            entry.FailingSince ??= now;
            entry.LastAsked = now;
            entry.Endpoint = endpoint ?? entry.Endpoint;
            entry.LastError = error ?? entry.LastError;
            // Once away, a later failure is logged only when its error is another one.
            if (entry.Announced && entry.LastError is { } latest && latest != entry.LoggedError)
            {
                entry.LoggedError = latest;
                line = LogLine(name, entry.Endpoint, latest);
            }
        }
        if (began)
        {
            Keep();
        }
        if (line is not null)
        {
            log?.Invoke(line);
        }
    }

    /// <summary>
    /// Whether the peer has failed for longer than the bound. The first time it is, the node says so. A failure read from the file and not yet said
    /// does not make a peer away until it has failed again since the start: it may have come back while the node was down.
    /// </summary>
    public bool IsAway(string name)
    {
        string? title = null;
        string? line = null;
        lock (_gate)
        {
            if (!_peers.TryGetValue(name, out var entry) || entry.FailingSince is not { } since || time.GetUtcNow() - since <= bound() || (!entry.Announced && !entry.FailedThisRun))
            {
                return false;
            }
            if (!entry.Announced)
            {
                entry.Announced = true;
                title = Line(name, since);
                entry.LoggedError = entry.LastError;
                line = LogLine(name, entry.Endpoint, entry.LastError);
            }
        }
        if (title is not null)
        {
            Keep();
        }
        if (line is not null)
        {
            log?.Invoke(line);
        }
        if (title is not null)
        {
            said?.Invoke(PeerAway.Kind, title, "Every read, the PR stream and a recheck leave it out without asking; a probe asks it every 10 minutes and at once on a network change, a command a person waits on asks it once, and its first answer makes it a peer again.");
        }
        return true;
    }

    /// <summary>When the peer began failing, if it is away; null otherwise.</summary>
    public DateTimeOffset? AwaySince(string name) => IsAway(name) ? Since(name) : null;

    /// <summary>Every peer away now, with since when, by name.</summary>
    public IReadOnlyList<(string Name, DateTimeOffset Since)> Away()
    {
        string[] names;
        lock (_gate)
        {
            names = [.. _peers.Keys];
        }
        return [.. names.Where(IsAway).SelectMany(n => Since(n) is { } since ? new[] { (n, since) } : []).OrderBy(a => a.n, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The line that says a peer is away: <c>LE1 away since 2026-11-24 14:03 UTC: skipped until it answers</c>.</summary>
    public static string Line(string name, DateTimeOffset since) =>
        $"{name} away since {since.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC: skipped until it answers";

    private DateTimeOffset? Since(string name)
    {
        lock (_gate)
        {
            return _peers.TryGetValue(name, out var entry) ? entry.FailingSince : null;
        }
    }
}

/// <summary>The kinds of the lines <see cref="PeerPresence"/> says.</summary>
public static class PeerAway
{
    /// <summary>A peer went away.</summary>
    public const string Kind = "peer-away";

    /// <summary>An away peer answered again.</summary>
    public const string Returned = "peer-back";

    /// <summary>What the node does with a line <see cref="PeerPresence"/> says: a Handled card on the node, <see cref="Kind"/> or <see cref="Returned"/>.</summary>
    /// <param name="state">The node state, asked for at the first line so the presence ledger can be made before it.</param>
    public static Action<string, string, string> Cards(Func<NodeState> state) => (kind, title, detail) => _ = kind == Returned
        ? state().RaiseCard(CardBin.Handled, PeerAway.Returned, Verbs.NodeTarget, title, detail)
        : state().RaiseCard(CardBin.Handled, PeerAway.Kind, Verbs.NodeTarget, title, detail);
}

/// <summary>A call on a peer that is away: skipped with no network attempt. An <see cref="IOException"/>, so every catch of an unreachable peer takes it.</summary>
public sealed class PeerAwayException(string peer, DateTimeOffset since) : IOException(PeerPresence.Line(peer, since))
{
    public string Peer { get; } = peer;

    public DateTimeOffset Since { get; } = since;
}

/// <summary>The fleet with each peer's outcomes kept in a <see cref="PeerPresence"/>, and a call on an away peer refused at once.</summary>
public sealed class PresenceFleet(IFleet inner, PeerPresence presence) : IFleet
{
    /// <summary>The fleet underneath, whose peers the probe asks.</summary>
    public IFleet Inner => inner;

    public PeerPresence Presence => presence;

    public IReadOnlyList<IFleetPeer> Peers() => [.. inner.Peers().Select(p => (IFleetPeer)new Watched(p, presence, guarded: true))];

    /// <summary>
    /// The same watched peers without the away guard: a call on an away peer goes through once, bounded by the peer's own read budget. An answer
    /// (a refusal included) makes it a peer again, a failure keeps its mark.
    /// </summary>
    public IReadOnlyList<IFleetPeer> PeersAsking() => [.. inner.Peers().Select(p => (IFleetPeer)new Watched(p, presence, guarded: false))];

    public IReadOnlyCollection<string>? Names() => inner.Names();

    // Asked for now and then, and no peer of the ledger's.
    public IFleetPeer? At(HeldGrant was) => inner.At(was);

    private sealed class Watched(IFleetPeer peer, PeerPresence presence, bool guarded) : IFleetPeer
    {
        public string Name => peer.Name;

        public string Endpoint => peer.Endpoint;

        public bool HasGrant => peer.HasGrant;

        public bool InFleet => peer.InFleet;

        public string? HeldAs => peer.HeldAs;

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => CallAsync(() => peer.NodeAsync(cancellationToken), cancellationToken);

        public Task<FleetWord?> TellFleetAsync(FleetWord word, CancellationToken cancellationToken) => CallAsync(() => peer.TellFleetAsync(word, cancellationToken), cancellationToken);

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => CallAsync(() => peer.ReposAsync(cancellationToken), cancellationToken);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => CallAsync(() => peer.LoadAsync(cancellationToken), cancellationToken);

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => CallAsync(() => peer.SendAsync(command, cancellationToken), cancellationToken);

        public async IAsyncEnumerable<PullRequestsRow> PullRequestsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Guard();
            await using var rows = peer.PullRequestsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool more;
                try
                {
                    more = await rows.MoveNextAsync().ConfigureAwait(false);
                }
                catch (NotPairedException)
                {
                    presence.Answered(Name);
                    throw;
                }
                catch (Exception ex) when (FleetAdmission.Unreachable(ex))
                {
                    Failed(ex, cancellationToken);
                    throw;
                }
                presence.Answered(Name);
                if (!more)
                {
                    yield break;
                }
                yield return rows.Current;
            }
        }

        // The peer's job rows (pilot #229), watched as its PR rows are: an away peer is skipped, a drop starts its away clock, a row is an answer.
        public async IAsyncEnumerable<PeerJobRows> JobsAsync(PeerStreamPoint? after, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Guard();
            await using var rows = peer.JobsAsync(after, cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool more;
                try
                {
                    more = await rows.MoveNextAsync().ConfigureAwait(false);
                }
                catch (NotPairedException)
                {
                    presence.Answered(Name);
                    throw;
                }
                catch (Exception ex) when (FleetAdmission.Unreachable(ex))
                {
                    Failed(ex, cancellationToken);
                    throw;
                }
                presence.Answered(Name);
                if (!more)
                {
                    yield break;
                }
                yield return rows.Current;
            }
        }

        public Task<string[]> JobLastLinesAsync(string remoteId, CancellationToken cancellationToken) => CallAsync(() => peer.JobLastLinesAsync(remoteId, cancellationToken), cancellationToken);

        public Task<JobRow?> FindJobAsync(string remoteId, CancellationToken cancellationToken) => CallAsync(() => peer.FindJobAsync(remoteId, cancellationToken), cancellationToken);

        public Task<RepoGitHubRead[]?> RepoGitHubReadsAsync(IReadOnlyCollection<string> repos, CancellationToken cancellationToken) => CallAsync(() => peer.RepoGitHubReadsAsync(repos, cancellationToken), cancellationToken);

        public Task<CommandResult> CancelJobAsync(string remoteId, string who, CancellationToken cancellationToken) => CallAsync(() => peer.CancelJobAsync(remoteId, who, cancellationToken), cancellationToken);

        private static string ErrorOf(Exception ex) => FleetAdmission.FirstLine(ex.Message);

        private void Guard()
        {
            if (guarded && presence.AwaySince(Name) is { } since)
            {
                throw new PeerAwayException(Name, since);
            }
        }

        // A call its caller cancelled (a shutdown, a budget) says nothing of the peer, so it starts no away clock; a caller that keeps a budget
        // of its own and still waits tells the ledger itself (FleetAdmission). A timeout of the fleet underneath is a TimeoutException, not a cancel.
        private void Failed(Exception ex, CancellationToken cancellationToken)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                presence.Failed(Name, peer.Endpoint, ErrorOf(ex));
            }
        }

        private async Task<T> CallAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
        {
            Guard();
            try
            {
                var answer = await call().ConfigureAwait(false);
                presence.Answered(Name);
                return answer;
            }
            catch (PeerAnswerLateException)
            {
                // A late answer to a write: the peer connected and took it, so it is no failure of the peer and starts no away clock.
                throw;
            }
            catch (NotPairedException)
            {
                // It answered, and does not let this machine in any more: no waiting changes that, so no away clock runs.
                presence.Answered(Name);
                throw;
            }
            catch (Exception ex) when (FleetAdmission.Unreachable(ex))
            {
                Failed(ex, cancellationToken);
                throw;
            }
        }
    }
}

/// <summary>Tells the probe the machine may have a network again (it woke, or an adapter came up).</summary>
public interface IWakeSignal
{
    /// <summary>Calls <paramref name="onWake"/> on each signal, from any thread; disposing the result stops it.</summary>
    IDisposable Subscribe(Action onWake);
}

/// <summary>
/// The production wake signal: the network changing. No power event is used, since after Modern Standby (or a sleep) the adapter comes back up and
/// raises these, they are in the box on every platform and they are AOT-safe, with no Win32 call or package.
/// </summary>
/// <remarks>
/// Its name must not end in <c>Signal</c> (#2044): DIR.Lib's SignalDirectoryGenerator takes every public, non-abstract <c>*Signal</c> type in an
/// assembly that references DIR.Lib.SignalBus as a bus signal and, in a Debug build, emits <c>SignalDirectory</c> for it. Named
/// <c>NetworkWakeSignal</c> (PIL1890), it made the Debug publish on main fail with CS0101/CS0111: the node's Debug build got <c>SignalDirectory</c> twice.
/// NoPublicSignalTypeTests keeps such a name out of Pilot.Node.
/// </remarks>
public sealed class NetworkWake : IWakeSignal
{
    public IDisposable Subscribe(Action onWake)
    {
        var address = new NetworkAddressChangedEventHandler((_, _) => onWake());
        var availability = new NetworkAvailabilityChangedEventHandler((_, _) => onWake());
        NetworkChange.NetworkAddressChanged += address;
        NetworkChange.NetworkAvailabilityChanged += availability;
        return new Subscription(address, availability);
    }

    private sealed class Subscription(NetworkAddressChangedEventHandler address, NetworkAvailabilityChangedEventHandler availability) : IDisposable
    {
        public void Dispose()
        {
            NetworkChange.NetworkAddressChanged -= address;
            NetworkChange.NetworkAvailabilityChanged -= availability;
        }
    }
}

/// <summary>
/// Asks each away peer every <see cref="Every"/> through the fleet underneath, which skips nothing; its first answer makes the peer a peer again.
/// A wake signal (#1890) asks them at once, and while one stays away again after each <see cref="Settle"/> step, since the network may not be up at the
/// first instant; a burst of signals gives one probe. Every wait is the timer or the signal, with the stopping token.
/// A node that was started with peers kept from before (#2211) asks the away ones once at the start, so one that came back is a peer again at once.
/// </summary>
public sealed class PeerProbe(PresenceFleet fleet, TimeProvider time, IWakeSignal? wake = null, Action<string>? log = null) : BackgroundService
{
    /// <summary>How often an away peer is tried.</summary>
    public TimeSpan Every { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The waits between probes after a wake while a peer is still away, before going back to <see cref="Every"/>.</summary>
    public IReadOnlyList<TimeSpan> Settle { get; init; } = [TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1)];

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        // One slot: signals that arrive while one is pending coalesce.
        var signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        IDisposable? subscription = null;
        try
        {
            subscription = wake?.Subscribe(() => signals.Writer.TryWrite(true));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A platform that cannot watch the network (a restricted container) keeps the timer alone; the node must not stop for a faster probe.
            log?.Invoke($"PeerProbe cannot watch the network, probing on the timer only: {ex.Message}");
        }
        using var watching = subscription;
        var wait = Every;
        var step = -1;
        try
        {
            if (fleet.Presence.HasKept)
            {
                // Names that cannot be read now forget nobody.
                if (fleet.Names() is { } names)
                {
                    fleet.Presence.ForgetKept(names);
                }
                await ProbeAsync(stopping).ConfigureAwait(false);
            }
            while (!stopping.IsCancellationRequested)
            {
                if (await WaitAsync(signals.Reader, wait, stopping).ConfigureAwait(false))
                {
                    while (signals.Reader.TryRead(out _))
                    {
                    }
                    step = 0;
                }
                await ProbeAsync(stopping).ConfigureAwait(false);
                if (step >= 0 && step < Settle.Count && fleet.Presence.Away().Count > 0)
                {
                    wait = Settle[step++];
                }
                else
                {
                    step = -1;
                    wait = Every;
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>Waits for the timer or a signal, whichever comes first; true when it was a signal.</summary>
    private async Task<bool> WaitAsync(ChannelReader<bool> signals, TimeSpan delay, CancellationToken stopping)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var timer = Task.Delay(delay, time, either.Token);
        var signal = signals.WaitToReadAsync(either.Token).AsTask();
        var first = await Task.WhenAny(timer, signal).ConfigureAwait(false);
        await either.CancelAsync().ConfigureAwait(false);
        stopping.ThrowIfCancellationRequested();
        return first == signal && signal.IsCompletedSuccessfully && signal.Result;
    }

    /// <summary>Asks every peer that is away once, within the read budget.</summary>
    public async Task ProbeAsync(CancellationToken cancellationToken)
    {
        var away = fleet.Presence.Away().Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (away.Count == 0)
        {
            return;
        }
        foreach (var peer in fleet.Inner.Peers().Where(p => away.Contains(p.Name)))
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(HeldTokenFleet.ReadBudget);
            try
            {
                await peer.NodeAsync(budget.Token).ConfigureAwait(false);
                fleet.Presence.Answered(peer.Name);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                // Still silent: it stays away, and only a changed error is logged again.
                fleet.Presence.Failed(peer.Name, peer.Endpoint, FleetAdmission.FirstLine(ex.Message));
            }
        }
    }
}
