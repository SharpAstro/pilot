using System.Net.WebSockets;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The fleet side of admission: what the reachable peers say (their flights, sessions and settings), which node keeps the Opus count,
/// the leases that node keeps for the others' sessions, and the messages that carry a claim, a renewal and a setting between nodes.
/// The keeper is the lowest machine prefix among this node and the machines of its fleet that it reaches (<see cref="IFleetPeer.InFleet"/>), so every node that reaches the same
/// ones picks the same one. A node that reaches none counts what it knows, and says so. A machine outside the fleet has no part in it: its sessions and flights are not counted, it is
/// asked for nothing, and what it says of a cap is not taken.
/// </summary>
public sealed class FleetAdmission(string machine, TimeProvider time)
{
    /// <summary>What one peer said: its name and what it reported.</summary>
    public sealed record Reached(IFleetPeer Peer, string Name, NodeInfo Info, FleetLoad Load);

    /// <summary>The peers as last read: those that answered, and why the others are not counted.</summary>
    /// <param name="Known">How many machines of the fleet this node knows of, answering or not.</param>
    public sealed record View(DateTimeOffset At, IReadOnlyList<Reached> Peers, IReadOnlyList<string> NotCounted, int Known)
    {
        /// <summary>Peers that are away (PIL1312): named with since when, not asked, and not said again as not counted.</summary>
        public IReadOnlyList<string> Away { get; init; } = [];

        /// <summary>The names the peers in <see cref="NotCounted"/> go by (each peer's grant key and its machine prefix), so a wait can be matched to a silent peer without parsing the note text.</summary>
        public IReadOnlyList<string> NotCountedNames { get; init; } = [];
    }

    /// <summary>A machine prefix is letters then digits (DE1, SE2, LE1); a host label like <c>pilot</c> in <c>pilot.lan</c> is not one and must not match a repo or role word.</summary>
    private static readonly System.Text.RegularExpressions.Regex MachinePrefixShape = new("^[A-Za-z]+[0-9]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The names a peer goes by: its grant key (the machine name, or the address of an old grant with no name) and, for a DNS host like <c>DE1.local:47731</c>, its first label <c>DE1</c>, which is the machine prefix a lease label says only when the host is named by it. An address keyed by IP has no prefix to learn from a node that never answered, so a lease label does not match it.</summary>
    public static IEnumerable<string> NamesOf(string peerName)
    {
        yield return peerName;
        var host = peerName.Split(':', 2)[0];
        var label = host.Split('.', 2)[0];
        if (label != peerName && MachinePrefixShape.IsMatch(label))
        {
            yield return label;
        }
    }

    private sealed record Lease(string Node, string Identity, string Label, string? Model, DateTimeOffset Expires, DateTimeOffset Since);

    private readonly object _lock = new();
    private readonly Dictionary<string, Lease> _leases = new(StringComparer.Ordinal);
    private View? _view;

    public IFleet? Fleet { get; set; }

    /// <summary>How long a lease lasts without a renewal: each node renews its own every sweep, so a node that stops answering loses its slots after this.</summary>
    public TimeSpan LeaseFor { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>How long a slot this node took for itself is held before its session shows (the start is out and the tracker has not listed it).</summary>
    public TimeSpan ReserveFor { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a claim has before a renewal that does not list it drops it: the session it was taken for is still starting.</summary>
    public TimeSpan ClaimGrace { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How long what was read of the peers is used again; a read that found a peer silent is kept six times as long, so a start never waits on a dead node at every ask.</summary>
    public TimeSpan ViewFor { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a peer has to answer a read or a claim.</summary>
    public TimeSpan Budget { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The identity a session of <paramref name="role"/> on <paramref name="flight"/> has in a claim and in the session list that follows it; empty for none.</summary>
    public static string IdentityOf(AdmissionRole role, string? flight) =>
        flight is null ? "" : $"{role.ToString().ToLowerInvariant()}:{flight.ToUpperInvariant()}";

    /// <summary>The last read, empty before there is one: no wait on a peer.</summary>
    public View Cached => _view ?? new View(DateTimeOffset.MinValue, [], [], 0);

    /// <summary>The peers as read now, or as read within <see cref="ViewFor"/>; reading them takes at most <see cref="Budget"/>.</summary>
    public View Current()
    {
        if (Fleet is null)
        {
            return Cached;
        }
        var seen = _view;
        if (seen is not null && time.GetUtcNow() - seen.At < (seen.NotCounted.Count > 0 ? ViewFor * 6 : ViewFor))
        {
            return seen;
        }
        return Task.Run(() => RefreshAsync(CancellationToken.None)).GetAwaiter().GetResult();
    }

    /// <summary>Forgets what was read, so the next ask reads the peers again (a peer just failed to answer a claim).</summary>
    public void Forget() => _view = null;

    /// <summary>Reads every machine of the fleet (its node info and its load) and keeps what it found.</summary>
    public async Task<View> RefreshAsync(CancellationToken cancellationToken)
    {
        var peers = (Fleet?.Peers() ?? []).Where(p => p.InFleet).ToList();
        using var expiry = new CancellationTokenSource(Budget, time);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        var reads = await Task.WhenAll(peers.Select(p => ReadAsync(p, budget.Token, cancellationToken, (Fleet as PresenceFleet)?.Presence)));
        var view = new View(time.GetUtcNow(), [.. reads.Select(r => r.Reached).OfType<Reached>()], [.. reads.Select(r => r.Why).OfType<string>()], peers.Count)
        {
            Away = [.. reads.Select(r => r.Away).OfType<string>()],
            NotCountedNames = [.. peers.Zip(reads, (peer, read) => (peer, read)).Where(x => x.read.Why is not null).SelectMany(x => NamesOf(x.peer.Name))],
        };
        _view = view;
        return view;
    }

    // The presence ledger does not count a cancelled call as the peer failing, since the call cannot tell its caller's cancel from a budget;
    // so this read's own budget running out while the caller still waits is told to it here, and a peer that hangs past it still goes away.
    private static async Task<(Reached? Reached, string? Why, string? Away)> ReadAsync(IFleetPeer peer, CancellationToken budget, CancellationToken caller, PeerPresence? presence)
    {
        try
        {
            var info = await peer.NodeAsync(budget);
            var load = await peer.LoadAsync(budget);
            return (new Reached(peer, info.MachinePrefix.Length > 0 ? info.MachinePrefix : peer.Name, info, load), null, null);
        }
        catch (PeerAwayException away)
        {
            return (null, null, PeerPresence.Line(peer.Name, away.Since));
        }
        catch (NotPairedException refused)
        {
            return (null, refused.Message, null);
        }
        catch (Exception ex) when (Unreachable(ex) && !caller.IsCancellationRequested)
        {
            if (ex is OperationCanceledException && budget.IsCancellationRequested)
            {
                presence?.Failed(peer.Name, peer.Endpoint, FirstLine(ex.Message));
            }
            return (null, $"{peer.Name} (did not answer: {FirstLine(ex.Message)})", null);
        }
    }

    internal static string FirstLine(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no reason given";

    /// <summary>Whether <paramref name="ex"/> is a peer that could not be asked (rather than a refusal or a bug).</summary>
    public static bool Unreachable(Exception ex) => ex is HttpRequestException or IOException or TimeoutException or WebSocketException or OperationCanceledException;

    /// <summary>The machine that keeps the fleet's Opus count and settings: the lowest prefix of this node and the peers it reached.</summary>
    public string Owner(View view) => view.Peers.Select(p => p.Name).Append(machine).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).First();

    /// <summary>Whether this node keeps the count.</summary>
    public bool IsOwner(View view) => string.Equals(Owner(view), machine, StringComparison.OrdinalIgnoreCase);

    /// <summary>The keeper as a peer, null when it is this node.</summary>
    public Reached? OwnerPeer(View view) => view.Peers.FirstOrDefault(p => string.Equals(p.Name, Owner(view), StringComparison.OrdinalIgnoreCase));

    /// <summary>The reason text for peers that were not counted: <c>peers not counted: DE1.local:47731 (did not answer: ...)</c>; null when every peer was counted.</summary>
    public static string? Note(View view) => view.NotCounted.Count == 0 ? null : $"peers not counted: {string.Join("; ", view.NotCounted)}";

    /// <summary>The peers' flights as admission's graph takes them, each on its node.</summary>
    public static IEnumerable<FleetFlight> FlightsOf(View view) => view.Peers.SelectMany(FlightsOf);

    private static IEnumerable<FleetFlight> FlightsOf(Reached peer)
    {
        var live = (peer.Load.Sessions ?? []).Where(s => !s.Archived && s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle
            && s.Role is SessionRole.Worker or SessionRole.Reviewer or SessionRole.Planner)
            .SelectMany(s => s.Flight is { } liveFlight ? new[] { (Flight: liveFlight, Session: s) } : [])
            .ToLookup(x => x.Flight, x => x.Session, StringComparer.OrdinalIgnoreCase);
        foreach (var f in peer.Load.Flights)
        {
            // The same rule as this node's own flights (#1521). A peer's load with no Legs keeps the session-only reading; a peer's starts out are
            // not known here, and its recorded flying leg is a leg row of the load.
            var legs = peer.Load.Legs?.Where(l => string.Equals(l.Flight, f.Code, StringComparison.OrdinalIgnoreCase)).ToArray();
            var recorded = legs?.Where(l => l is { State: LegState.Flying, Worker: not null, Wait: null }).Select(_ => AdmissionRole.Worker) ?? [];
            var (phase, byPlannerOnly, fixDue) = AdmissionPhases.Read(f, peer.Load.Sessions is null ? null : live[f.Code], legs, recorded, asking: false);
            var waits = f.Connections.Select(c => new FlightWait(peer.Name, c, WaitKind.Connection))
                .Concat(f.PeerConnections.Select(c => new FlightWait(c.Node, c.Code, WaitKind.PeerConnection)))
                .Concat(f.PackageWaits.Select(w => new FlightWait(peer.Name, w.Producer, WaitKind.Package)));
            if (f.FoldedInto is { } into)
            {
                waits = waits.Append(new FlightWait(peer.Name, into, WaitKind.Fold));
            }
            var level = f.HasPriorityField ? f.IssuePriority : IssuePriorities.HasLabel(f.GitHubLabel) ? IssuePriority.High : null;
            yield return new FleetFlight(peer.Name, f.Code, f.Repo, phase)
            {
                Waits = [.. waits],
                Priority = IssuePriorities.IsPriority(f.HasPriorityField, f.IssuePriority, f.GitHubLabel),
                Level = level,
                Place = QueueOrder.LiveRank(f.QueuePlace, level),
                Given = f.QueuePlace?.Given == true,
                Since = f.CreatedAt,
                ReviewNext = AdmissionPhases.ReviewNext(f, legs),
                ByPlannerOnly = byPlannerOnly,
                FixDue = fixDue,
            };
        }
    }

    /// <summary>The cap and the repo mode the fleet uses: the keeper's, as it publishes them; this node's own when it keeps the count or the keeper says none.</summary>
    public (int OpusCap, bool OneFlightPerRepo) Settings(View view, RoleModels local) =>
        OwnerPeer(view) is { } owner && !IsOwner(view)
            ? (owner.Info.OpusCap ?? local.OpusCap, owner.Info.OneFlightPerRepo ?? local.OneFlightPerRepo)
            : (local.OpusCap, local.OneFlightPerRepo);

    // The keeper's side ---------------------------------------------------------------------------------------------

    private static string KeyOf(string node, string identity) => node.ToUpperInvariant() + "/" + identity;

    private void Purge(DateTimeOffset now)
    {
        foreach (var key in _leases.Where(l => l.Value.Expires <= now).Select(l => l.Key).ToArray())
        {
            _leases.Remove(key);
        }
    }

    /// <summary>The leases in force.</summary>
    public AdmissionLease[] Leases()
    {
        lock (_lock)
        {
            Purge(time.GetUtcNow());
            return [.. _leases.Values.OrderBy(l => l.Since).Select(l => new AdmissionLease(l.Node, l.Label, l.Model, l.Expires))];
        }
    }

    /// <summary>
    /// A session of <paramref name="node"/> asks for an Opus slot, counted against the keeper's own sessions (<paramref name="own"/>) and every other lease.
    /// Taken, it is a lease (a slot this node holds for itself is a short reservation). <paramref name="force"/> takes it past the cap (a priority flight),
    /// which still counts. A claim already held is renewed, never counted twice.
    /// </summary>
    public AdmissionDecision Claim(string node, string identity, string label, string? model, int cap, IReadOnlyList<FleetSession> own, bool force = false)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            Purge(now);
            var key = KeyOf(node, identity);
            var sessions = own.Where(s => s.Key != key)
                .Concat(_leases.Values.Where(l => KeyOf(l.Node, l.Identity) != key).Select(l => new FleetSession(l.Node, l.Label, l.Model) { Identity = l.Identity })).ToArray();
            if (!force && Admission.Decide(new AdmissionInput(sessions, [], cap, false), new AdmissionRequest(AdmissionRole.Worker, model, node)) is AdmissionDecision.Wait wait)
            {
                return wait;
            }
            var mine = string.Equals(node, machine, StringComparison.OrdinalIgnoreCase);
            var since = _leases.TryGetValue(key, out var held) ? held.Since : now;
            _leases[key] = new Lease(node, identity, label, model, now + (mine ? ReserveFor : LeaseFor), since);
            return new AdmissionDecision.Admit();
        }
    }

    /// <summary>
    /// <paramref name="node"/> lists the Opus sessions it has: its leases become those, renewed. One it no longer lists is freed, unless it was taken
    /// within <see cref="ClaimGrace"/> (its session is still starting).
    /// </summary>
    public void Sync(string node, IEnumerable<(string Identity, string Label, string? Model)> sessions)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            Purge(now);
            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (identity, label, model) in sessions)
            {
                var key = KeyOf(node, identity);
                listed.Add(key);
                _leases[key] = new Lease(node, identity, label, model, now + LeaseFor, _leases.TryGetValue(key, out var held) ? held.Since : now);
            }
            foreach (var gone in _leases.Where(l => string.Equals(l.Value.Node, node, StringComparison.OrdinalIgnoreCase) && !listed.Contains(l.Key) && now - l.Value.Since >= ClaimGrace).Select(l => l.Key).ToArray())
            {
                _leases.Remove(gone);
            }
        }
    }

    // The sender's side ---------------------------------------------------------------------------------------------

    /// <summary>The marker the keeper puts before who a refused claim is behind, after its why (PIL1190).</summary>
    internal const string BehindMarker = "\nbehind: ";

    /// <summary>Asks <paramref name="owner"/> for a slot: null when it is taken, else the wait with who it is behind. Throws when the owner cannot be asked.</summary>
    public AdmissionDecision.Wait? SendClaim(Reached owner, string identity, string label, string? model, AdmissionRole role, string? flight, bool force)
    {
        var result = Send(owner.Peer, new CommandRequest
        {
            Verb = Verbs.AdmissionClaim, Target = Verbs.NodeTarget, Who = machine,
            Args = [machine, identity, label, model ?? "", role.ToString(), flight ?? "", force ? "force" : ""],
        });
        if (result.Ok)
        {
            return null;
        }
        var error = result.Error ?? "the keeper of the count refused it";
        var cut = error.IndexOf(BehindMarker, StringComparison.Ordinal);
        return cut < 0 ? new AdmissionDecision.Wait(error) : new AdmissionDecision.Wait(error[..cut], error[(cut + BehindMarker.Length)..]);
    }

    /// <summary>Tells <paramref name="owner"/> which Opus sessions this node has now (its leases there become those). Throws when the owner cannot be asked.</summary>
    public void SendSync(Reached owner, IEnumerable<FleetSession> sessions) => Send(owner.Peer, new CommandRequest
    {
        Verb = Verbs.AdmissionSync, Target = Verbs.NodeTarget, Who = machine,
        Args = [machine, .. sessions.Select(s => $"{(s.Identity.Length > 0 ? s.Identity : s.Label)}|{s.Label}|{s.Model}")],
    });

    /// <summary>Sends a setting to the node that keeps it for the fleet. Throws when it cannot be asked.</summary>
    public CommandResult SendSetting(Reached owner, string key, string[] values) => Send(owner.Peer, new CommandRequest
    {
        Verb = Verbs.AdmissionSetting, Target = Verbs.NodeTarget, Who = machine, Args = [key, .. values],
    });

    private CommandResult Send(IFleetPeer peer, CommandRequest command) =>
        Task.Run(async () =>
        {
            using var budget = new CancellationTokenSource(Budget);
            try
            {
                return await peer.SendAsync(command, budget.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"{peer.Name} did not answer within {Budget.TotalSeconds:0} s");
            }
        }).GetAwaiter().GetResult();
}
