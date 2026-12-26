using System.Net.WebSockets;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A flight connected to a flight another node flies (#375): held until that node says the flight landed (or its PR merged). The
/// wait is the flight's (<see cref="FlightRow.PeerConnections"/>), so a restart loses none; <see cref="PeerConnectionWatch"/> looks at
/// it on a cycle. A node that cannot be asked keeps the flight held and the reason is shown on the wait (<see cref="PeerConnection.Note"/>).
/// A flight goes on by the word of a machine of the fleet or by GitHub's. A machine outside it (<see cref="IFleetPeer.InFleet"/>) says that there is
/// something to look at, and GitHub's record of the waited-for flight's own branch then ends the wait or not.
/// </summary>
public sealed partial class FlightCommander
{
    /// <summary>A flight a peer node flies, as that node reports it, and whether that node is of this one's fleet.</summary>
    public sealed record PeerFound(string Node, FlightRow Flight, bool InFleet);

    /// <summary>
    /// What one peer said: the node's name and its flights, or why it could not be asked. A peer that did not answer still carries the
    /// name it was last known by (<see cref="_peerNames"/>), when it ever answered; <paramref name="Unanswered"/> tells one that was asked
    /// and did not answer from one that was never asked (no grant held, or refused), and <paramref name="InFleet"/> one of the fleet from any other.
    /// </summary>
    private sealed record PeerRead(string? Node, FlightRow[]? Flights, string? Why, bool Unanswered = false, bool InFleet = false);

    /// <summary>
    /// The node name each peer endpoint last answered with, remembered in memory from every answered read, so a peer that stops answering
    /// is still known by name. Empty after a restart: a peer is named again by the first look it answers.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _peerNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The name a peer says it has (its machine prefix, or its endpoint where it has none), remembered under its endpoint.</summary>
    private string Learn(IFleetPeer peer, NodeInfo info)
    {
        var node = info.MachinePrefix.Length > 0 ? info.MachinePrefix : peer.Name;
        _peerNames[peer.Name] = node;
        return node;
    }

    private string? NameOf(IFleetPeer peer) => _peerNames.TryGetValue(peer.Name, out var node) ? node : null;

    /// <summary>The last copy of each granted peer's flights and legs, fed by every read that answers (#894); null for a node built without one.</summary>
    public FleetCopy? Copy { get; set; }

    /// <summary>What wakes the watchtower on autopilot: told which machine of the fleet answers and which does not (PIL1285); null for a node built without.</summary>
    public AutopilotWakes? Wakes { get; set; }

    // One outside the fleet may come and go as it likes: that wakes nobody here.
    private void NotePeer(IFleetPeer peer, string node, bool answers)
    {
        if (peer.InFleet)
        {
            Wakes?.NotePeer(node, answers);
        }
    }

    /// <summary>
    /// Reads every granted peer once under <see cref="PeerBudget"/>, which keeps <see cref="Copy"/> fresh (<see cref="FleetCopyWatch"/>).
    /// A peer that does not answer changes nothing. Returns how many answered.
    /// </summary>
    public async Task<int> CopyPeersAsync(CancellationToken cancellationToken)
    {
        var peers = (Fleet?.Peers() ?? []).Where(p => p.HasGrant).ToList();
        if (Copy is null || peers.Count == 0)
        {
            return 0;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(PeerBudget);
        var reads = await Task.WhenAll(peers.Select(p => ReadAllFlightsAsync(p, budget.Token, cancellationToken)));
        return reads.Count(r => r.Flights is not null);
    }

    /// <summary>
    /// The flights each reachable peer has with <paramref name="code"/> on this repo (matched by its GitHub remote, as paths are each
    /// machine's own), landed ones included, and why any peer could not be read. A peer that does not hold the repo says nothing.
    /// </summary>
    public async Task<(List<PeerFound> Found, List<string> Why)> FindOnPeersAsync(string repoPath, string code, CancellationToken cancellationToken)
    {
        var gitHub = RepoCatalog.GitHubOf(Path.Combine(repoPath, ".git"));
        var found = new List<PeerFound>();
        var why = new List<string>();
        var peers = Fleet?.Peers() ?? [];
        if (peers.Count == 0 || gitHub is null)
        {
            return (found, why);
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(PeerBudget);
        var reads = await Task.WhenAll(peers.Select(p => ReadPeerFlightsAsync(p, gitHub, budget.Token, cancellationToken)));
        for (var i = 0; i < reads.Length; i++)
        {
            var read = reads[i];
            if (read.Why is not null)
            {
                why.Add(read.Why);
            }
            var rows = read.Node is { } readNode
                ? (read.Flights ?? []).Where(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)).Select(f => new PeerFound(readNode, f, read.InFleet)).ToList()
                : [];
            if (rows.Count == 0 && read.Flights is not null && read.Node is { } archivedNode && await ArchivedOnPeerAsync(peers[i], gitHub, code, budget.Token, cancellationToken) is { } archived)
            {
                // A flight the peer archived is no longer in its snapshot, but it is the landed flight it was: the peer is asked for it by name.
                rows.Add(new PeerFound(archivedNode, archived, read.InFleet));
            }
            found.AddRange(rows);
        }
        return (found, why);
    }

    /// <summary>
    /// The flight <paramref name="code"/> as <paramref name="peer"/> archived it (<see cref="Verbs.ArchivedFlight"/>), when it did and the flight is of
    /// <paramref name="gitHub"/>'s repo (by its name, as a flight's <c>Repo</c> is its checkout's folder); null when it did not, when it is an older node that refuses the verb, or when it cannot be asked.
    /// </summary>
    private static async Task<FlightRow?> ArchivedOnPeerAsync(IFleetPeer peer, string gitHub, string code, CancellationToken budget, CancellationToken caller)
    {
        try
        {
            var answer = await peer.SendAsync(new CommandRequest { Verb = Verbs.ArchivedFlight, Target = Verbs.FlightTarget(code), Who = "node" }, budget);
            return answer is { Ok: true, ArchivedFlight: { } archived } && string.Equals(archived.Row.Repo, gitHub[(gitHub.LastIndexOf('/') + 1)..], StringComparison.OrdinalIgnoreCase) ? archived.Flight : null;
        }
        catch (Exception) when (!caller.IsCancellationRequested)
        {
            // Only a look for a flight the peer's snapshot did not list: whatever stops it, the flight is then simply not found there.
            return null;
        }
    }

    /// <summary>
    /// Whether flight <paramref name="code"/> of the peer <paramref name="node"/> has landed, as <see cref="LookAtPeerConnectionsAsync"/> reads a
    /// wait: the peer says its row landed (not moved to another node, not folded into a flight), or its PR is merged on GitHub, which alone counts for a machine
    /// outside the fleet. The peers are asked under <see cref="PeerBudget"/>, so a slow one never holds the caller; a peer that does not answer, or lists no such flight, is
    /// false (not landed as far as is known), never an error. Does not take the lock.
    /// </summary>
    public async Task<bool> PeerFlightLandedAsync(FlightRow flight, string code, string node, CancellationToken cancellationToken)
    {
        var (found, _) = await FindOnPeersAsync(flight.RepoPath, code, cancellationToken);
        if (found.Where(p => string.Equals(p.Node, node, StringComparison.OrdinalIgnoreCase)).MaxBy(p => p.InFleet) is not { Flight: var row } peer)
        {
            return false;
        }
        if (!peer.InFleet)
        {
            return MayHaveLanded(row) && (await GitHubSaysAsync(flight.RepoPath, WaitFor(peer), cancellationToken)).Ended;
        }
        if (row.State == FlightState.Landed)
        {
            return row.MovedTo is null && row.FoldedInto is null;
        }
        return row.PullRequest is not null && github is not null && await MergedOnGitHubAsync(flight.RepoPath, row, cancellationToken);
    }

    /// <summary>Flight <paramref name="code"/> as the peer named <paramref name="node"/> lists it, whatever repo it is of, and why that peer could not be read.</summary>
    private async Task<(List<PeerFound> Found, List<string> Why)> FindOnNodeAsync(string node, string code, CancellationToken cancellationToken)
    {
        var found = new List<PeerFound>();
        var why = new List<string>();
        var peers = Fleet?.Peers() ?? [];
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(PeerBudget);
        var reads = await Task.WhenAll(peers.Select(p => ReadAllFlightsAsync(p, budget.Token, cancellationToken)));
        foreach (var read in reads.Where(r => string.Equals(r.Node, node, StringComparison.OrdinalIgnoreCase)))
        {
            if (read.Node is { } readNode)
            {
                found.AddRange((read.Flights ?? []).Where(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)).Select(f => new PeerFound(readNode, f, read.InFleet)));
            }
        }
        why.AddRange(reads.Where(r => r.Why is not null && (r.Node is null || string.Equals(r.Node, node, StringComparison.OrdinalIgnoreCase))).Select(r => r.Why).OfType<string>());
        return (found, why);
    }

    private async Task<PeerRead> ReadPeerFlightsAsync(IFleetPeer peer, string? gitHub, CancellationToken budget, CancellationToken caller)
    {
        if (!peer.HasGrant)
        {
            return new PeerRead(NameOf(peer), null, $"{peer.Name}: no grant is held for it");
        }
        try
        {
            if (await peer.ReposAsync(budget) is not { } repos)
            {
                return new PeerRead(NameOf(peer), null, NodeClient.RefusedHeldGrant(peer.Name));
            }
            var info = await peer.NodeAsync(budget);
            var node = Learn(peer, info);
            NotePeer(peer, node, true);
            // A peer that does not hold the repo flies nothing of it: the wait is then for the flight to show.
            var checkout = gitHub is null ? null : repos.FirstOrDefault(r => string.Equals(r.GitHub, gitHub, StringComparison.OrdinalIgnoreCase))?.Path;
            if (checkout is null)
            {
                return new PeerRead(node, [], null, InFleet: peer.InFleet);
            }
            var load = await peer.LoadAsync(budget);
            Copy?.Record(node, load);
            return new PeerRead(node, [.. load.Flights.Where(f => SamePath(f.RepoPath, checkout))], null, InFleet: peer.InFleet);
        }
        catch (NotPairedException refused)
        {
            return new PeerRead(NameOf(peer), null, refused.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException or WebSocketException && !caller.IsCancellationRequested)
        {
            NotePeer(peer, NameOf(peer) ?? peer.Name, false);
            return new PeerRead(NameOf(peer), null, $"{peer.Name}: it did not answer ({FirstLineOf(ex.Message)})", Unanswered: true);
        }
    }

    private static string FirstLineOf(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no reason given";

    /// <summary>
    /// Connects <paramref name="flight"/> to flight <paramref name="code"/> of another node: found on a reachable peer, it is recorded
    /// as a wait, which ends when that node says it landed. A flight that has landed already is nothing to wait for. When no peer lists
    /// it, the connect is refused, unless the flight is named by <paramref name="knownNode"/> (an answered overlap knew it there) and a
    /// peer could not be asked: it is then held, with the reason shown, until that node answers. Called under the lock.
    /// </summary>
    private async Task<string?> ConnectPeerAsync(FlightRow flight, string code, string? knownNode, CancellationToken cancellationToken)
    {
        var (wait, landed) = await ResolvePeerWaitAsync(flight.RepoPath, flight.Code, code, knownNode, cancellationToken);
        flight = Find(Verbs.FlightTarget(flight.Code));
        if (wait is null)
        {
            return landed;
        }
        if (flight.PeerConnections.Any(c => string.Equals(c.Code, wait.Code, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        state.PutFlight(Settle(flight with { PeerConnections = [.. flight.PeerConnections, wait] }));
        return $"{flight.Code} waits for {wait.Code} on {wait.Node}: it flies when that node says it landed";
    }

    /// <summary>
    /// Finds the flight <paramref name="code"/> on a reachable peer for the flight <paramref name="selfCode"/> (this node's, or one being made) and says what it
    /// waits for: the wait to record, or, when that flight has landed already, a line saying there is nothing to wait for. Throws when no peer lists it (see
    /// <see cref="ConnectPeerAsync"/>) or when it already waits for <paramref name="selfCode"/>. Called under the lock; the lock is let go while peers are asked.
    /// </summary>
    private async Task<(PeerConnection? Wait, string? Landed)> ResolvePeerWaitAsync(string repoPath, string selfCode, string code, string? knownNode, CancellationToken cancellationToken, bool underLock = true)
    {
        // A create holds the one-at-a-time create lock and not the commander's lock, so it has none to let go.
        Task<T> Ask<T>(Func<Task<T>> call) => underLock ? OffLockAsync(call) : call();
        var (found, why) = await Ask(() => FindOnPeersAsync(repoPath, code, cancellationToken));
        if (found.Count == 0 && knownNode is not null)
        {
            // A flight of another repo (a follow-up's) is never in the same-repo lookup: the node that holds it is asked for all its flights.
            var (named, namedWhy) = await Ask(() => FindOnNodeAsync(knownNode, code, cancellationToken));
            found.AddRange(named);
            why.AddRange(namedWhy);
        }
        // Where a machine outside the fleet lists it too, the one of the fleet counts.
        if (found.MaxBy(p => p.InFleet) is { } peer)
        {
            if (peer is { InFleet: true, Flight.State: FlightState.Landed })
            {
                return (null, $"{peer.Flight.Code} has landed on {peer.Node} already: {selfCode} has nothing to wait for");
            }
            if (peer.Flight.Connections.Contains(selfCode, StringComparer.OrdinalIgnoreCase))
            {
                throw new FlightException($"{selfCode} cannot wait for {peer.Flight.Code} on {peer.Node}: it already waits for {selfCode}, so neither would leave");
            }
            // The peer's wait for a flight of another node is in its PeerConnections (its Connections hold codes of its own node's flights only).
            if (peer.Flight.PeerConnections.Any(c => string.Equals(c.Code, selfCode, StringComparison.OrdinalIgnoreCase)))
            {
                throw new FlightException($"{selfCode} cannot wait for {peer.Flight.Code} on {peer.Node}: it already waits for {selfCode} on {Machine}, so neither would leave");
            }
            return (WaitFor(peer), null);
        }
        if (knownNode is not null && why.Count > 0)
        {
            return (new PeerConnection { Code = code, Node = knownNode, Since = time.GetUtcNow(), Branch = Planes.BranchOf(code), Note = $"{knownNode} could not be asked: {string.Join("; ", why)}", UnreachableSince = time.GetUtcNow() }, null);
        }
        throw new FlightException($"There is no flight {code} on this node{(why.Count > 0 ? $", and a node could not be asked: {string.Join("; ", why)}" : " or on a reachable one")}");
    }

    /// <summary>
    /// The wait for <paramref name="peer"/>'s flight, with what GitHub is asked about it. Of a machine outside the fleet only a branch that is the flight's own is kept: the PR, the issue and the repo are
    /// its word alone, and what ends the wait then is GitHub's record of that branch.
    /// </summary>
    private PeerConnection WaitFor(PeerFound peer)
    {
        var wait = new PeerConnection { Code = peer.Flight.Code, Node = peer.Node, Since = time.GetUtcNow() };
        return peer.InFleet ? wait with { Branch = peer.Flight.Branch, PullRequest = peer.Flight.PullRequest, Issue = peer.Flight.Issue, Repo = peer.Flight.Repo }
            : wait with { Branch = IsOwnBranch(peer.Flight.Code, peer.Flight.Branch) ? peer.Flight.Branch : null };
    }

    // Whether a flight of a machine outside the fleet is worth a question to GitHub: one still flying without a PR has nothing to show there.
    private static bool MayHaveLanded(FlightRow row) => row.State == FlightState.Landed || row.PullRequest is not null;

    /// <summary>
    /// One look at every wait for a flight of another node: each peer is asked once what it flies, a wait whose flight landed (or whose
    /// PR merged) is dropped and the flight flies when nothing else holds it, a flight folded into another is waited for as that one, and a
    /// node that cannot be asked, or lists no such flight, keeps the flight held with the reason on the wait. Returns how many waits ended.
    /// </summary>
    public async Task<int> LookAtPeerConnectionsAsync(CancellationToken cancellationToken)
    {
        var ended = await LookAtPeersAsync(cancellationToken);
        // The backstop (#818): a hold that outlived a merged PR or a closed issue, which the look above did not lift, is rung once.
        await RingMergedHoldsAsync(cancellationToken);
        return ended;
    }

    private async Task<int> LookAtPeersAsync(CancellationToken cancellationToken)
    {
        // First, a wait for a flight of this node that moved away becomes a wait on the node it moved to, so this look asks that node (#818).
        await FollowMovedFlightsAsync(cancellationToken);
        var waiting = state.Flights().Where(f => f.State != FlightState.Landed && f.PeerConnections.Length > 0).ToList();
        if (waiting.Count == 0)
        {
            return 0;
        }
        var peers = Fleet?.Peers() ?? [];
        var reads = await Task.WhenAll(peers.Select(async p => (Peer: p, Read: await ReadAllFlightsAsync(p, cancellationToken))));

        // Asked off the lock: GitHub takes as long as it takes. Each wait is answered with what the node said of it.
        var ended = 0;
        foreach (var seen in waiting)
        {
            var next = new List<(PeerConnection Was, PeerConnection Answer)>();
            var landedWaits = new List<PeerConnection>();
            foreach (var wait in seen.PeerConnections)
            {
                var (answer, over, landed) = await AnswerAsync(seen, wait, reads.Select(r => r.Read).ToList(), cancellationToken);
                if (over)
                {
                    ended++;
                }
                if (landed)
                {
                    landedWaits.Add(wait);
                }
                if (answer is not null)
                {
                    next.Add((wait, answer));
                }
            }
            await _one.WaitAsync(cancellationToken);
            try
            {
                // Recorded over the flight as it is now, never a copy read before the peers were asked.
                if (state.Flights().FirstOrDefault(f => f.Code == seen.Code) is { State: not FlightState.Landed } now)
                {
                    // The one place a peer's landing is written on the waiter's follow-up rows (pilot #1718): a failed leg's restart reads it there.
                    MarkFollowUpsLanded(now.Code, landedWaits);
                    // Read again: the copy above predates the mark, and putting it back would write the mark away.
                    now = state.Flights().First(f => f.Code == seen.Code);
                    var kept = now.PeerConnections.Where(c => !seen.PeerConnections.Any(s => s.Code == c.Code && s.Node == c.Node))
                        // A wait disconnected while the peers were asked is not put back by the answer about it.
                        .Concat(next.Where(n => now.PeerConnections.Any(c => c.Code == n.Was.Code && c.Node == n.Was.Node)).Select(n => n.Answer))
                        .ToArray();
                    if (!kept.SequenceEqual(now.PeerConnections))
                    {
                        state.PutFlight(Settle(WaitsHere(now with { PeerConnections = kept })));
                    }
                }
            }
            finally
            {
                _one.Release();
            }
        }
        return ended;
    }

    /// <summary>All of a peer's flights and its name, or why it could not be asked.</summary>
    private Task<PeerRead> ReadAllFlightsAsync(IFleetPeer peer, CancellationToken cancellationToken) => ReadAllFlightsAsync(peer, cancellationToken, cancellationToken);

    /// <summary>All of a peer's flights and its name, read under <paramref name="budget"/> (the caller's own token ends the read for good).</summary>
    private async Task<PeerRead> ReadAllFlightsAsync(IFleetPeer peer, CancellationToken budget, CancellationToken caller)
    {
        if (!peer.HasGrant)
        {
            return new PeerRead(NameOf(peer), null, $"{peer.Name}: no grant is held for it");
        }
        try
        {
            var info = await peer.NodeAsync(budget);
            var node = Learn(peer, info);
            NotePeer(peer, node, true);
            var load = await peer.LoadAsync(budget);
            Copy?.Record(node, load);
            return new PeerRead(node, load.Flights, null, InFleet: peer.InFleet);
        }
        catch (NotPairedException refused)
        {
            return new PeerRead(NameOf(peer), null, refused.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or WebSocketException or OperationCanceledException && !caller.IsCancellationRequested)
        {
            NotePeer(peer, NameOf(peer) ?? peer.Name, false);
            return new PeerRead(NameOf(peer), null, $"{peer.Name}: it did not answer ({FirstLineOf(ex.Message)})", Unanswered: true);
        }
    }

    /// <summary>The wait as the peers' answers leave it (null once it is over), and whether it is over.</summary>
    /// <summary>Sets <see cref="CrossRepoFollowUp.Landed"/> on the rows of <paramref name="code"/> whose flight is one of <paramref name="waits"/> (code and node), the peer having reported it landed. Under the lock.</summary>
    private void MarkFollowUpsLanded(string code, IReadOnlyList<PeerConnection> waits)
    {
        if (waits.Count == 0)
        {
            return;
        }
        var now = time.GetUtcNow();
        state.UpdateFlight(code, f => f with
        {
            RepoFollowUps = [.. f.RepoFollowUps.Select(u => u.Landed is null && u.Flight is { } fc
                && waits.Any(w => string.Equals(w.Code, fc, StringComparison.OrdinalIgnoreCase) && string.Equals(w.Node, u.Node, StringComparison.OrdinalIgnoreCase))
                ? u with { Landed = now } : u)],
        });
    }

    private async Task<(PeerConnection? Wait, bool Over, bool Landed)> AnswerAsync(FlightRow flight, PeerConnection wait, IReadOnlyList<PeerRead> reads, CancellationToken cancellationToken)
    {
        // A wait recorded before a fold followed its survivor carries the folded flight's branch, PR and issue: those are not read for
        // this code, so they are dropped and the branch is the code's own, until a look at the node says them again.
        if (wait.Branch is not null && !IsOwnBranch(wait.Code, wait.Branch))
        {
            wait = wait with { Branch = null, PullRequest = null, Issue = null };
        }
        var read = reads.Where(r => r.Flights is not null && string.Equals(r.Node, wait.Node, StringComparison.OrdinalIgnoreCase)).MaxBy(r => r.InFleet);
        if (read is null)
        {
            // GitHub is the record both nodes share: a merged PR or a closed issue ends the wait whether or not the node answers (#753).
            var (ended, _, pr) = await GitHubSaysAsync(WaitRepoPath(flight, wait), wait, cancellationToken);
            if (ended)
            {
                return (null, true, false);
            }
            // Only a peer this node knows by that name, asked and silent, is "not on the LAN". A peer that answered once is known by the
            // name it gave; one never answered since this node started has none, so the node waited for is not told apart from it by name.
            var named = reads.FirstOrDefault(r => r.Flights is null && string.Equals(r.Node, wait.Node, StringComparison.OrdinalIgnoreCase));
            var nameless = reads.Count(r => r is { Flights: null, Node: null, Unanswered: true });
            if (named is { Unanswered: true })
            {
                return (await UnreachableAsync(flight, wait, named.Why ?? "it did not answer", pr), false, false);
            }
            if (named is null && nameless > 0)
            {
                // Which of the silent peers this is cannot be said. A wait already held as unreachable (from before a restart) stays so; any
                // other is not called unreachable on a guess: the hold says what is known, that the node was not among those reached.
                return wait.UnreachableSince is not null
                    ? (wait with { Note = UnreachableNote(wait.Node, wait.UnreachableSince.Value, pr) }, false, false)
                    : (wait with { Note = $"{wait.Node} was not among the nodes reached", UnreachableSince = null }, false, false);
            }
            // Not a peer this node has a grant for (or one it holds none for, named): said so, and not reported as off the LAN.
            return (wait with { Note = $"{wait.Node} is not a node this one holds a grant for", UnreachableSince = null }, false, false);
        }
        // The peer's flights of the one repo: its own checkout's path is its own, so the flight is matched by its code.
        var row = (read.Flights ?? []).FirstOrDefault(f => string.Equals(f.Code, wait.Code, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            if ((await GitHubSaysAsync(WaitRepoPath(flight, wait), wait, cancellationToken)).Ended)
            {
                return (null, true, false);
            }
            return (wait with { Note = $"{wait.Node} lists no flight {wait.Code}", UnreachableSince = null }, false, false);
        }
        if (!read.InFleet)
        {
            if (!MayHaveLanded(row))
            {
                return (wait with { Note = null, UnreachableSince = null }, false, false);
            }
            var (merged, _, said) = await GitHubSaysAsync(WaitRepoPath(flight, wait), wait, cancellationToken);
            if (merged)
            {
                return (null, true, true);
            }
            // A folded flight's own branch normally gets no merged PR, and this node does not follow the fold on the word of one outside the fleet.
            var note = row.State != FlightState.Landed ? null
                : row.FoldedInto is { } survived ? $"{wait.Node} says it was folded into {survived}, but is outside this fleet, so the wait does not follow it: mcp__pilot__flight_disconnect ends it ({said})"
                : $"{wait.Node} says it landed, but is outside this fleet: the wait ends once its PR is merged on GitHub ({said})";
            return (wait with { Note = note, UnreachableSince = null }, false, false);
        }
        // What the node last said of the flight is kept on the wait, for the look that cannot ask it.
        wait = wait with { UnreachableSince = null, Branch = row.Branch, PullRequest = row.PullRequest ?? wait.PullRequest, Issue = row.Issue, Repo = row.Repo };
        if (row.State == FlightState.Landed)
        {
            // Moved to another node: landed there, not landed at all, so the wait follows it (to this node too, made a wait of its own then).
            if (row.MovedTo is { } movedTo)
            {
                return (wait with { Node = movedTo.To, Note = null }, false, false);
            }
            // Folded into another flight: its work is that one's now, so the wait is for that one.
            if (row.FoldedInto is not { } into)
            {
                return (null, true, true);
            }
            // The wait now points at the survivor, so what GitHub is asked about is the survivor's branch, PR and issue, never the folded one's.
            // A survivor the peer does not list falls back to the code's plain branch, which is a guess: a flight made from a tracker story
            // carries a suffix (flight/pil30-sc-101645) that only the listed row knows.
            var survivor = (read.Flights ?? []).FirstOrDefault(f => string.Equals(f.Code, into, StringComparison.OrdinalIgnoreCase));
            return (wait with
            {
                Code = into, Note = null,
                Branch = survivor?.Branch ?? Planes.BranchOf(into), PullRequest = survivor?.PullRequest, Issue = survivor?.Issue, Repo = survivor?.Repo ?? wait.Repo,
            }, false, false);
        }
        if (row.PullRequest is not null && github is not null && await MergedOnGitHubAsync(WaitRepoPath(flight, wait), row, cancellationToken))
        {
            return (null, true, true);
        }
        return (wait with { Note = null }, false, false);
    }

    /// <summary>
    /// The wait of a known peer that did not answer, held as unreachable. The hold says it in words (#753); the technical reason is in the
    /// node's log, once, at the first look.
    /// </summary>
    private async Task<PeerConnection> UnreachableAsync(FlightRow flight, PeerConnection wait, string why, string pr)
    {
        var since = wait.UnreachableSince ?? time.GetUtcNow();
        if (wait.UnreachableSince is null)
        {
            await Error.WriteLineAsync($"{flight.Code}: {wait.Node} could not be asked for {wait.Code}: {why}");
        }
        return wait with { Note = UnreachableNote(wait.Node, since, pr), UnreachableSince = since };
    }

    /// <summary>Where this says what it would have said on stderr: the node's log; nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>
    /// Whether the branch is the code's own, in any of its real forms: the plain <c>flight/pil30</c>, or that followed by a tracker suffix
    /// (<c>flight/pil30-sc-101645</c>, <see cref="WorkItem.BranchSuffix"/>). The dash keeps <c>flight/pil30</c> from owning <c>flight/pil300</c>.
    /// </summary>
    internal static bool IsOwnBranch(string code, string branch)
    {
        var own = Planes.BranchOf(code);
        return string.Equals(branch, own, StringComparison.OrdinalIgnoreCase)
            || branch.StartsWith(own + "-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The note of a wait whose node cannot be asked (#753):<c>SE1 is not on the LAN since 21:10; its PR #738 is open</c>.</summary>
    internal static string UnreachableNote(string node, DateTimeOffset since, string pr) =>
        $"{node} is not on the LAN since {since.ToLocalTime():HH:mm}; {pr}";

    /// <summary>
    /// Whether GitHub says the waited-for flight is done (its PR merged, or its recorded issue closed), and its PR in words as that same
    /// look read it (<c>its PR #738 is open</c>, <c>no PR yet</c>). Not ended on doubt, an error or no github.
    /// Asked is false when there was no answer (a failed read, or nothing to ask with), so a caller can tell it from "not done".
    /// </summary>
    private async Task<(bool Ended, bool Asked, string Pr)> GitHubSaysAsync(string? repoPath, PeerConnection wait, CancellationToken cancellationToken)
    {
        if (github is null)
        {
            return (false, false, wait.PullRequest is { } known ? $"its PR is #{known}" : "no PR yet");
        }
        // A repo cloned nowhere on this node cannot be asked: not ended on doubt.
        if (repoPath is null)
        {
            return (false, false, wait.PullRequest is { } seen ? $"its PR is #{seen}" : "no PR yet");
        }
        try
        {
            var branch = wait.Branch ?? Planes.BranchOf(wait.Code);
            var pr = await github.PullRequestAsync(repoPath, branch, cancellationToken);
            if (pr is { State: "MERGED" } && (wait.PullRequest is null || pr.Number == wait.PullRequest))
            {
                return (true, true, $"its PR #{pr.Number} is merged");
            }
            var words = pr is null ? "no PR yet" : $"its PR #{pr.Number} is {pr.State.ToLowerInvariant()}";
            bool? closed = wait.Issue is > 0 and var issue ? await github.IssueClosedAsync(repoPath, issue, cancellationToken) : false;
            return (closed == true, closed is not null, words);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // FlightException from gh, or a failed process start (a missing folder): either way one wait's doubt never takes the look down.
            return (false, false, "GitHub could not be asked about its PR");
        }
    }

    /// <summary>
    /// The folder GitHub is asked about a wait in (#1978): the waited-for flight's repo, or null when that repo is cloned nowhere here (not asked). <see cref="PeerConnection.Repo"/> is a folder name, a follow-up row's repo is owner/name; each is compared as it stands. A null <see cref="PeerConnection.Repo"/> (a wait stored before it was
    /// known) first takes the held flight's follow-up row for that flight; a repo equal to the held flight's, or none found, is the held flight's own folder.
    /// Another repo is located as <see cref="FollowUpPath"/> does.
    /// </summary>
    private string? WaitRepoPath(FlightRow held, PeerConnection wait)
    {
        var repo = wait.Repo ?? held.RepoFollowUps.FirstOrDefault(u => string.Equals(u.Flight, wait.Code, StringComparison.OrdinalIgnoreCase))?.Repo;
        if (repo is not { Length: > 0 } || string.Equals(repo, held.Repo, StringComparison.OrdinalIgnoreCase))
        {
            return held.RepoPath;
        }
        var path = FollowUpPath(held, new CrossRepoFollowUp { Repo = repo, Issue = 0, Title = "" });
        return github is not null && github.IsCloned(path) ? path : null;
    }

    /// <summary>Whether the peer flight's PR merged, as GitHub says now (its branch is looked up in the given clone of the repo); false when it cannot say.</summary>
    private async Task<bool> MergedOnGitHubAsync(string? repoPath, FlightRow peerRow, CancellationToken cancellationToken)
    {
        try
        {
            return github is not null && repoPath is not null && await github.PullRequestAsync(repoPath, peerRow.Branch, cancellationToken) is { State: "MERGED" } pr && pr.Number == peerRow.PullRequest;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }
}
