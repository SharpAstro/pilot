using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>The other nodes of the fleet, as this node reaches them: those it holds a grant for. A test stands in fake ones.</summary>
public interface IFleet
{
    /// <summary>Every peer this node knows of, reachable or not.</summary>
    IReadOnlyList<IFleetPeer> Peers();

    /// <summary>
    /// The peers for a command a person waits on (a move by hand, create-flight routing, a follow-up flight): a peer the node holds as away is
    /// asked once, within the read budget, instead of skipped, so one that is back is judged on its answer (#1890). The loops keep <see cref="Peers"/>.
    /// By default the same peers, for a fleet that keeps no presence.
    /// </summary>
    IReadOnlyList<IFleetPeer> PeersAsking() => Peers();

    /// <summary>
    /// A machine that nothing is held for, by <paramref name="was"/>, what was held for it until it went from the fleet: it may have to hear of a removal still (<see cref="FleetOut.Unheard"/>). Null for a fleet that reaches
    /// none but its peers.
    /// </summary>
    IFleetPeer? At(HeldGrant was) => null;
}

/// <summary>One peer node: what is read of it to judge it, and the create-flight sent to it.</summary>
public interface IFleetPeer
{
    /// <summary>The node's name as held: its machine name (<c>SE1</c>).</summary>
    string Name { get; }

    /// <summary>The <c>host:port</c> it is reached at now: where it announces itself, else the last address it answered at.</summary>
    string Endpoint { get; }

    /// <summary>Whether this node holds a grant for it: the two are paired.</summary>
    bool HasGrant { get; }

    /// <summary>
    /// Whether it is a machine of this one's fleet (<see cref="NodeLan.IsOfFleet(LanPeerKey)"/>). What such a machine read from GitHub, and what it says of its flights, is taken here. One that this machine only
    /// commands (paired one way, or reached over SSH) is given work and asked as any other, but what it says starts nothing here. A peer that does not say is none.
    /// </summary>
    bool InFleet => false;

    /// <summary>
    /// What is held for it, as a text that changes when this machine is connected or paired anew. A stream is opened under it: what follows the peer opens its
    /// stream again, on the peer as it is then, when it changes. Null for a peer that keeps none.
    /// </summary>
    string? HeldAs => null;

    /// <summary>What the peer says it is. Throws when it cannot be reached.</summary>
    Task<NodeInfo> NodeAsync(CancellationToken cancellationToken);

    /// <summary>The repos under the peer's roots; null when the peer refuses the grant held for it. Throws when it cannot be reached.</summary>
    Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken);

    /// <summary>The peer's usage and flights as it last published them. Throws when it cannot be reached.</summary>
    Task<FleetLoad> LoadAsync(CancellationToken cancellationToken);

    /// <summary>Sends <paramref name="command"/> to the peer, under the held grant: its result, or why it was refused.</summary>
    Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken);

    /// <summary>
    /// The peer's PR read as it changes (#834): the one it holds now, then each new one, until the stream ends or throws. By default the one
    /// read <see cref="LoadAsync"/> gives and then the end, which is all a peer with no event stream can say.
    /// </summary>
    async IAsyncEnumerable<PullRequestsRow> PullRequestsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if ((await LoadAsync(cancellationToken).ConfigureAwait(false)).PullRequests is { } row)
        {
            yield return row;
        }
    }

    /// <summary>
    /// The peer's job rows as they change (pilot #229): its in-play snapshot's jobs (<see cref="PeerJobRows.Snapshot"/>: a job it does not list is not in play there), then each
    /// <see cref="JobAddedEvent"/> and <see cref="JobChangedEvent"/> row, until the stream ends or throws. By default nothing, which is all a peer with no event stream can say.
    /// </summary>
    async IAsyncEnumerable<PeerJobRows> JobsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        yield break;
    }

    /// <summary>The last lines of the peer's job <paramref name="remoteId"/>, oldest first (its job log route). Throws when the peer cannot be reached or does not have the job.</summary>
    Task<string[]> JobLastLinesAsync(string remoteId, CancellationToken cancellationToken) => Task.FromResult<string[]>([]);

    /// <summary>The peer's row of job <paramref name="remoteId"/> as its history holds it (what its in-play snapshot left out), or null when it has none. Throws when the peer cannot be reached.</summary>
    Task<JobRow?> FindJobAsync(string remoteId, CancellationToken cancellationToken) => Task.FromResult<JobRow?>(null);

    /// <summary>
    /// The peer's last whole GitHub read of <paramref name="repos"/> (<c>owner/name</c>) by its repo watch (#1503), those it has; none (null) from a peer that
    /// cannot say (an older node answers 404). Throws when the peer cannot be reached.
    /// </summary>
    Task<RepoGitHubRead[]?> RepoGitHubReadsAsync(IReadOnlyCollection<string> repos, CancellationToken cancellationToken) => Task.FromResult<RepoGitHubRead[]?>(null);

    /// <summary>
    /// Tells the peer who is in the fleet (<see cref="NodeLan.TellFleetAsync"/>) and gets its own word, or null when it has none to give: a peer from before that, or one that does not know this
    /// machine. Throws when it cannot be reached.
    /// </summary>
    Task<FleetWord?> TellFleetAsync(FleetWord word, CancellationToken cancellationToken) => Task.FromResult<FleetWord?>(null);

    /// <summary>Asks the peer to cancel its job <paramref name="remoteId"/> (<see cref="Verbs.CancelJob"/>), under the held grant: its result, or why it refused.</summary>
    Task<CommandResult> CancelJobAsync(string remoteId, string who, CancellationToken cancellationToken) =>
        SendAsync(new CommandRequest { Verb = Verbs.CancelJob, Target = Verbs.JobTarget(remoteId), Who = who }, cancellationToken);
}

/// <summary>What a peer's job stream says at once: <paramref name="Rows"/>, and whether they are its whole in-play list (its snapshot) or only the ones that changed.</summary>
public sealed record PeerJobRows(JobRow[] Rows, bool Snapshot);

/// <summary>What a node does to hand a flight to a peer (<see cref="Verbs.ReceiveFlight"/>, #376): the record it sends, and the send.</summary>
public static class FlightMoves
{
    /// <summary>
    /// The whole record of the flight <paramref name="code"/> as <paramref name="state"/> holds it: the flight, every leg, and the
    /// cards about it still open, from <paramref name="from"/>. The plane is not in it: the flight's branch is pushed first.
    /// Throws <see cref="FlightException"/> when there is no such flight.
    /// </summary>
    public static FlightMove Gather(NodeState state, string code, string from)
    {
        var flight = state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))
            ?? throw new FlightException($"there is no flight {code} to hand over");
        var legs = state.Legs(flight.Code);
        return new FlightMove
        {
            From = from,
            AfterLeg = legs.Where(l => l.State == LegState.Done).OrderByDescending(l => l.Order).FirstOrDefault()?.Name,
            GitHub = RepoCatalog.GitHubOf(Path.Combine(flight.RepoPath, ".git")),
            Flight = flight,
            Legs = legs,
            Cards = [.. state.Cards(openOnly: true).Where(c => c.Bin != CardBin.Handled && FlightMove.IsAbout(c, flight.Code))],
        };
    }

    /// <summary>Hands <paramref name="move"/> to <paramref name="peer"/>, as <paramref name="who"/>: its result, or why it was refused.</summary>
    public static Task<CommandResult> SendAsync(this IFleetPeer peer, FlightMove move, string who, CancellationToken cancellationToken) =>
        peer.SendAsync(move.Command(who), cancellationToken);
}

/// <summary>How loaded a peer is: its 5-hour window and its flights.</summary>
/// <param name="Usage">The account's usage as the peer last read it; null before it has read any.</param>
/// <param name="Flights">Every flight the peer has, landed ones included.</param>
/// <param name="PrReviews">Every PR review the peer has, closed ones included; none when it did not say.</param>
/// <param name="Sessions">Every session the peer tracks, which is what says whether a flight of it holds its repo; none when it did not say.</param>
/// <param name="Legs">Every leg of every flight the peer has; none when it did not say. What <see cref="FleetCopy"/> keeps, so a flight of a node that went down can still be read.</param>
/// <param name="PullRequests">The peer's PR read, with when and by whom each repo was read; none when it did not say.</param>
public sealed record FleetLoad(UsageRow? Usage, FlightRow[] Flights, PrReviewRow[]? PrReviews = null, SessionRow[]? Sessions = null, LegRow[]? Legs = null, PullRequestsRow? PullRequests = null);

/// <summary>Everything judging a peer takes, read of it; null where it could not be read.</summary>
/// <param name="Name">The peer's machine prefix, or its endpoint when it was not reached.</param>
/// <param name="Reached">Whether the peer answered at all (never tried for one this node holds no grant for).</param>
/// <param name="Granted">Whether this node holds a grant, and the peer accepts it.</param>
/// <param name="Maintenance">Whether the peer is in maintenance.</param>
/// <param name="AcceptsFleetFlights">Whether the peer is willing to take a flight another node routes to it.</param>
/// <param name="Checkout">The path of the peer's checkout of the repo's GitHub remote; null when it has none.</param>
/// <param name="Headroom">What is left of its 5-hour window, in percent; null when it has no figures.</param>
/// <param name="InTheAir">How many of its flights are flying.</param>
/// <param name="FailingSince">For an unreachable peer: when it began failing, from the presence ledger; null when not known.</param>
/// <param name="LastAsked">For an unreachable peer: when it was last asked and failed; null when not known.</param>
/// <param name="Error">For an unreachable peer: the error of that ask; null when not known.</param>
/// <param name="Labels">The peer's labels as it says them (<c>key=value</c>, #255); null when it did not say (an older node).</param>
/// <param name="Taints">The peer's taints as it says them (<c>key=value:NoSchedule</c>, #255); null when it did not say.</param>
public sealed record FleetPeerFacts(string Name, bool Reached, bool Granted, bool Maintenance, bool AcceptsFleetFlights, string? Checkout, double? Headroom, int InTheAir, string? Account = null, int? WireVersion = null,
    DateTimeOffset? FailingSince = null, DateTimeOffset? LastAsked = null, string? Error = null, string[]? Labels = null, string[]? Taints = null);

/// <summary>
/// What a create-flight asks of the node that takes it (#255), beyond a willing node with a checkout.
/// </summary>
/// <param name="Needs">What the node must have: a label (and value) or a taint of each key.</param>
/// <param name="CarriesPlacement">Whether the routed create-flight carries <c>--on</c>/<c>--needs</c>, which a peer below <see cref="Pilot.Commands.PlacementWire.MinWire"/> would read as title words.</param>
/// <param name="OverTaints">Whether taints are tolerated (the person named the node with <c>--on</c>).</param>
public sealed record FleetAsk(IReadOnlyList<NodeLabels.Need> Needs, bool CarriesPlacement, bool OverTaints = false)
{
    /// <summary>No needs and nothing carried: a plain maintenance route.</summary>
    public static readonly FleetAsk None = new([], false);
}

/// <summary>A peer judged: willing, or why not.</summary>
/// <param name="Reason">Why it does not qualify; null when it does.</param>
public sealed record FleetVerdict(string Name, string? Reason, FleetPeerFacts Facts)
{
    /// <summary>The reason as a line: <c>name: reason</c>, unless the reason already begins with the name (a refused grant does).</summary>
    public string? Said => Reason is null ? null : Reason.StartsWith(Name + " ", StringComparison.OrdinalIgnoreCase) ? Reason : $"{Name}: {Reason}";
}

/// <summary>
/// The choice of a node for a flight this node cannot take (#177): each peer judged willing or with its reason, the willing
/// ranked by 5-hour headroom, then by fewer flights in the air. Pure, so a test needs no node.
/// </summary>
public static class FleetChoice
{
    /// <summary>The headroom of a 5-hour window, in percent: all of it once the window has reset since the figures were written.</summary>
    public static double? HeadroomOf(UsageRow? usage, DateTimeOffset now) => usage?.FiveHour is { } window
        ? window.ResetsAt is { } resets && resets <= now ? 100 : Math.Clamp(100 - window.UsedPercent, 0, 100)
        : null;

    /// <summary>Why <paramref name="peer"/> does not qualify, checked in the order that what is read first decides what can be read next; null when it does.</summary>
    public static string? Reason(FleetPeerFacts peer, string? gitHub, FleetAsk? ask = null) =>
        !peer.Granted ? (peer.Reached ? NodeClient.RefusedHeldGrant(peer.Name) : "no grant")
        : !peer.Reached ? Unreachable(peer)
        : peer.Maintenance ? "in maintenance"
        : !peer.AcceptsFleetFlights ? "not willing (accept-fleet-flights is off)"
        : peer.Checkout is null ? (gitHub is null ? "no checkout (this repo has no GitHub remote to find it by)" : $"no checkout of {gitHub}")
        : ask is { CarriesPlacement: true } && peer.WireVersion is { } wire && wire < Pilot.Commands.PlacementWire.MinWire
            ? $"{OlderWire} (wire {wire}, --on and --needs need {Pilot.Commands.PlacementWire.MinWire}) that would take them as title words and place the flight nowhere in particular: update the node first"
        : ask is null ? null
        : NodeFit(ask, NodeLabels.ReadLabels(peer.Labels), NodeLabels.ReadTaints(peer.Taints));

    /// <summary>The start of the reason for a peer too old to take the placement arguments.</summary>
    public const string OlderWire = "runs an older pilot";

    /// <summary>The start of a reason for a node without a label a flight needs.</summary>
    public const string NoLabel = "no label ";

    /// <summary>The start of a reason for a node whose taint the flight does not tolerate.</summary>
    public const string Tainted = "tainted ";

    /// <summary>
    /// The lead of a refusal for a flight with <paramref name="needs"/> that no node took (#255), from each judged node's reason (null for one that was willing):
    /// <c>no node has data/star-removal</c> only when every node lacks a label it needs, <c>no willing node has data/star-removal</c> when some lack it and the rest
    /// did not take it for a reason of their own (maintenance, not willing, a taint, unreachable, a refusal on arrival), which the reasons after the lead name.
    /// Null when no node lacks a label, or the flight needs nothing.
    /// </summary>
    public static string? NeedsLead(IReadOnlyCollection<string> needs, IEnumerable<string?> reasons)
    {
        var all = reasons.ToList();
        if (needs.Count == 0 || !all.Any(Lacks))
        {
            return null;
        }
        return $"{(all.All(Lacks) ? "no node has" : "no willing node has")} {string.Join(", ", needs)}";

        static bool Lacks(string? reason) => reason?.StartsWith(NoLabel, StringComparison.Ordinal) == true;
    }

    /// <summary>
    /// Why a node with these labels and taints does not fit <paramref name="ask"/>, or null when it does: <c>no label data/star-removal</c>, or
    /// <c>tainted gpu-training (NoSchedule)</c> (the taints are only judged when they are not tolerated over, and after the labels).
    /// </summary>
    public static string? NodeFit(FleetAsk ask, IReadOnlyDictionary<string, string> labels, IReadOnlyList<NodeLabels.Taint> taints)
    {
        if (NodeLabels.Missing(ask.Needs, labels, taints) is { } missing)
        {
            return NoLabel + missing;
        }
        if (!ask.OverTaints && NodeLabels.Untolerated(ask.Needs, taints) is { } taint)
        {
            return $"{Tainted}{taint.Key}{(taint.Value.Length > 0 ? "=" + taint.Value : "")} ({NodeLabels.NoSchedule})";
        }
        return null;
    }

    private static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " UTC";

    /// <summary>An unreachable peer's reason: <c>unreachable since 2026-12-19 10:00 UTC, last asked 2026-12-19 10:05 UTC (timed out)</c>, leaving out what is not known.</summary>
    private static string Unreachable(FleetPeerFacts peer)
    {
        var parts = new List<string>();
        if (peer.FailingSince is { } since)
        {
            parts.Add($"since {Time(since)}");
        }
        if (peer.LastAsked is { } asked)
        {
            parts.Add($"last asked {Time(asked)}");
        }
        var said = "unreachable" + (parts.Count > 0 ? " " + string.Join(", ", parts) : "");
        return peer.Error is { Length: > 0 } error ? $"{said} ({error})" : said;
    }

    /// <summary>
    /// The advice that fits the reasons present among <paramref name="verdicts"/>, one clause per reason and naming the nodes: pair again for a
    /// refused grant, out of maintenance or accept-fleet-flights on only for those reasons, move again once an unreachable node answers, clone the
    /// repo for no checkout. Empty when no reason has advice.
    /// </summary>
    public static string Advice(IEnumerable<FleetVerdict> verdicts, string? gitHub, FleetAsk? ask = null)
    {
        var refused = new List<string>();
        var maintenance = new List<string>();
        var unwilling = new List<string>();
        var unreachable = new List<string>();
        var noCheckout = new List<string>();
        var unlabelled = new List<string>();
        var tainted = new List<string>();
        var older = new List<string>();
        foreach (var v in verdicts)
        {
            if (v.Reason is not { } reason)
            {
                continue;
            }
            var f = v.Facts;
            var bucket = !f.Granted ? (f.Reached ? refused : null)
                : !f.Reached ? unreachable
                : f.Maintenance ? maintenance
                : !f.AcceptsFleetFlights ? unwilling
                : f.Checkout is null ? noCheckout
                : reason.StartsWith(OlderWire, StringComparison.Ordinal) ? older
                : reason.StartsWith(Tainted, StringComparison.Ordinal) ? tainted
                : unlabelled;
            bucket?.Add(v.Name);
        }
        var clauses = new List<string>();
        if (refused.Count > 0)
        {
            clauses.Add($"pair again with {string.Join(", ", refused)}");
        }
        if (maintenance.Count > 0)
        {
            clauses.Add($"take {string.Join(", ", maintenance)} out of maintenance");
        }
        if (unwilling.Count > 0)
        {
            clauses.Add($"turn accept-fleet-flights on for {string.Join(", ", unwilling)}");
        }
        if (unreachable.Count > 0)
        {
            clauses.Add($"try again once {string.Join(", ", unreachable)} answers");
        }
        if (noCheckout.Count > 0)
        {
            clauses.Add(gitHub is null ? $"clone the repo on {string.Join(", ", noCheckout)}" : $"clone {gitHub} on {string.Join(", ", noCheckout)}");
        }
        if (older.Count > 0)
        {
            clauses.Add($"update {string.Join(", ", older)}");
        }
        if (unlabelled.Count > 0)
        {
            clauses.Add($"label {string.Join(", ", unlabelled)} (pilot node label <node> {(ask is { Needs.Count: > 0 } ? string.Join(" ", ask.Needs) : "key=value")})");
        }
        if (tainted.Count > 0)
        {
            clauses.Add($"name {string.Join(", ", tainted)} with --on or take its taint off");
        }
        return clauses.Count == 0 ? "" : char.ToUpperInvariant(clauses[0][0]) + string.Join("; ", clauses)[1..] + ".";
    }

    /// <summary>
    /// Every peer judged, the willing first: by more headroom (a peer with no figures last), then fewer flights in the air, then
    /// name; those that do not qualify after them, by name.
    /// </summary>
    public static IReadOnlyList<FleetVerdict> Judge(IEnumerable<FleetPeerFacts> peers, string? gitHub, FleetAsk? ask = null)
    {
        var verdicts = peers.Select(p => new FleetVerdict(p.Name, Reason(p, gitHub, ask), p)).ToList();
        return
        [
            .. verdicts.Where(v => v.Reason is null)
                .OrderByDescending(v => v.Facts.Headroom ?? -1)
                .ThenBy(v => v.Facts.InTheAir)
                .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase),
            .. verdicts.Where(v => v.Reason is not null).OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase),
        ];
    }
}

/// <summary>
/// The fleet as a node reaches it: one peer per grant held in <c>client-grants.json</c>, which keeps each under the node's machine name.
/// A peer is reached at the address its node announces now (<paramref name="heard"/>, the LAN peers this node hears, by their
/// <c>machine</c> property), else at the last address it answered at (the entry's hint); a peer that answers at another address than its
/// hint has the hint updated, so a node that changed network keeps its grant. One that was paired through its SSH forward is reached there only.
/// </summary>
/// <param name="tokenFile">The held grants.</param>
/// <param name="heard">The nodes heard announcing themselves on the LAN now; null when this node does not run discovery.</param>
/// <param name="time">The clock of the peers' load streams.</param>
/// <param name="ssh">The nodes reached through an SSH forward: a grant named like an entry is reached at the entry's forward when it announces nothing on the LAN.</param>
/// <param name="ofFleet">Whether the paired machine with that key is of this one's fleet (<see cref="IFleetPeer.InFleet"/>); null when there is none.</param>
public sealed class HeldTokenFleet(string tokenFile, Func<IReadOnlyList<LanPeer>>? heard = null, TimeProvider? time = null, SshNodeFile? ssh = null, Func<LanPeerKey, bool>? ofFleet = null) : IFleet
{
    // Each peer's load, from a stream kept open (#1445): by name, address and pairing, so a peer heard at a new address or paired anew
    // gets a stream of its own and the old one closes when nobody asks of it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PeerLoadStream> _loads = new(StringComparer.OrdinalIgnoreCase);

    private PeerLoadStream LoadsOf(HeldGrant grant, string endpoint) =>
        _loads.GetOrAdd($"{grant.Name}|{endpoint}|{grant.Token}", _ => new PeerLoadStream(async (since, stream, ct) =>
        {
            var client = new HeldGrantFile(tokenFile).Connect(endpoint, grant.Token, grant.Name);
            try
            {
                return new ClientPeerEvents(client, await client.OpenEventsAsync(since, stream, ct, PeerLoadStream.KeepAlive, scope: SnapshotScopes.InPlay, client: ClientKinds.Peer).ConfigureAwait(false));
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }, time ?? TimeProvider.System));

    /// <summary>A stream and the client it was opened on, disposed together.</summary>
    private sealed class ClientPeerEvents(NodeClient client, NodeEventStream events) : IPeerEvents
    {
        public ValueTask<NodeEvent?> ReadAsync(CancellationToken cancellationToken) => events.ReadAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await events.DisposeAsync().ConfigureAwait(false);
            client.Dispose();
        }
    }

    /// <summary>How long a peer has to answer a read before it counts as unreachable.</summary>
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(8);

    /// <summary>How long a peer has to page its history out (a job its in-play snapshot no longer lists is looked for there, pilot #229).</summary>
    public static readonly TimeSpan HistoryBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a peer has to answer a receive-flight: the node's own reply deadline (<c>NodeCommands.ReplyDeadline</c>, 90 s) and a margin, so a
    /// receiver that is slow answers "still running" rather than being given up on at <see cref="ReadBudget"/> while it goes on taking the flight.
    /// </summary>
    public static readonly TimeSpan HandOverBudget = TimeSpan.FromSeconds(100);

    /// <summary>
    /// How long a peer has to answer a write (create-flight and the rest): create-flight runs 6.6 to 10.6 s on a busy node (p95 about 11 s), so the
    /// read budget gave up on a peer that was making the flight. Two tries of this fit under the sender's own reply deadline (90 s).
    /// </summary>
    public static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(30);

    public IReadOnlyList<IFleetPeer> Peers()
    {
        var file = new HeldGrantFile(tokenFile);
        var announced = heard?.Invoke() ?? [];
        // Read with the grants, each call: a node added to ssh-nodes.json is reached at once.
        var forwards = ssh?.Read() ?? [];
        var peers = new List<IFleetPeer>();
        foreach (var grant in file.Read().OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            // One that was paired through its forward is looked for nowhere else, whatever is announced under its name.
            var now = forwards.Any(f => string.Equals(f.Local, grant.Address, StringComparison.OrdinalIgnoreCase)) ? null
                : announced.FirstOrDefault(p => string.Equals(p.Properties.GetValueOrDefault("machine"), grant.Name, StringComparison.OrdinalIgnoreCase))?.EndPoint.ToString().ToLowerInvariant();
            // The LAN address it announces now, else its SSH forward, else the hint: a laptop away from home reaches its VM through the tunnel.
            var forward = now is null
                ? forwards.FirstOrDefault(f => string.Equals(f.Name, grant.Name, StringComparison.OrdinalIgnoreCase))?.Local
                : null;
            var endpoint = now ?? forward ?? grant.Address;
            if (endpoint.Length > 0)
            {
                peers.Add(new RemotePeer(file, grant, endpoint, LoadsOf(grant, endpoint), forward is not null, ofFleet));
            }
        }
        return peers;
    }

    public IFleetPeer? At(HeldGrant was) => new RemotePeer(new HeldGrantFile(tokenFile), was, was.Address, LoadsOf(was, was.Address), viaForward: false, ofFleet);

    private sealed class RemotePeer(HeldGrantFile file, HeldGrant grant, string endpoint, PeerLoadStream loads, bool viaForward, Func<LanPeerKey, bool>? ofFleet) : IFleetPeer
    {
        public string Endpoint { get; } = endpoint;

        public string Name { get; } = grant.Name;

        public bool HasGrant => grant.Token is { Length: > 0 };

        // By its key, never by the name it gives, and asked anew each time: one that is taken out of the fleet is out at once.
        public bool InFleet => PairedNode.TryRead(grant.Token, out var key) && ofFleet?.Invoke(key) == true;

        public string? HeldAs => grant.Token;

        // Whether something else is held for the node than what this peer was made with (it was paired, connected again or forgotten). A stream then ends and
        // opens no more: it was opened to the machine that was held then, and what that one says is not taken.
        private bool Superseded => !file.Read().Any(e => string.Equals(e.Name, grant.Name, StringComparison.OrdinalIgnoreCase) && e.Token == grant.Token);

        // The next event of a stream, or null where it ends. The node ends it too once it has taken back what it was opened with, which after a pairing is no failure of it.
        private async Task<NodeEvent?> NextAsync(NodeEventStream events, CancellationToken cancellationToken)
        {
            try
            {
                var next = await events.ReadAsync(cancellationToken).ConfigureAwait(false);
                return Superseded ? null : next;
            }
            catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException && Superseded)
            {
                return null;
            }
        }

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => WithClientAsync((client, ct) => client.GetNodeAsync(ct), cancellationToken);

        public Task<FleetWord?> TellFleetAsync(FleetWord word, CancellationToken cancellationToken) =>
            WithClientAsync(async (client, ct) => (await client.TellFleetAsync(word, ct).ConfigureAwait(false)).Response, cancellationToken);

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => WithClientAsync(async (client, ct) =>
        {
            var envelope = await client.GetReposAsync(ct).ConfigureAwait(false);
            return envelope switch
            {
                { Success: true, Response: { } repos } => repos,
                { StatusCode: 401 or 403 } => null,
                _ => throw new HttpRequestException($"{Name} did not list its repos: {envelope.Error}"),
            };
        }, cancellationToken);

        // From the stream kept open for this peer (#1445): its first snapshot once, then the mirror its deltas keep, within the read budget.
        public async Task<FleetLoad> LoadAsync(CancellationToken cancellationToken)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(ReadBudget);
            FleetLoad load;
            try
            {
                load = await loads.LoadAsync(budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{Name} did not answer within {ReadBudget.TotalSeconds:0} s");
            }
            KeepHint();
            return load;
        }

        public async IAsyncEnumerable<PullRequestsRow> PullRequestsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (Superseded)
            {
                yield break;
            }
            using var client = file.Connect(Endpoint, grant.Token, grant.Name);
            await using var events = await client.OpenEventsAsync(since: null, stream: null, cancellationToken, scope: SnapshotScopes.InPlay, client: ClientKinds.Peer).ConfigureAwait(false);
            KeepHint();
            while (await NextAsync(events, cancellationToken).ConfigureAwait(false) is { } next)
            {
                var row = next switch
                {
                    SnapshotEvent snapshot => snapshot.PullRequests,
                    PullRequestsChangedEvent changed => changed.Row,
                    _ => null,
                };
                if (row is not null)
                {
                    yield return row;
                }
            }
        }

        // The peer's job rows, as the PR rows are read: its in-play snapshot's, then each added or changed one. The keep-alive ends a stream of a peer that stopped answering.
        public async IAsyncEnumerable<PeerJobRows> JobsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (Superseded)
            {
                yield break;
            }
            using var client = file.Connect(Endpoint, grant.Token, grant.Name);
            await using var events = await client.OpenEventsAsync(since: null, stream: null, cancellationToken, PeerLoadStream.KeepAlive, scope: SnapshotScopes.InPlay, client: ClientKinds.Peer).ConfigureAwait(false);
            KeepHint();
            while (await NextAsync(events, cancellationToken).ConfigureAwait(false) is { } next)
            {
                PeerJobRows? rows = next switch
                {
                    SnapshotEvent snapshot => new PeerJobRows(snapshot.Jobs ?? [], Snapshot: true),
                    JobAddedEvent added => new PeerJobRows([added.Job], Snapshot: false),
                    JobChangedEvent changed => new PeerJobRows([changed.Job], Snapshot: false),
                    _ => null,
                };
                if (rows is not null)
                {
                    yield return rows;
                }
            }
        }

        public async Task<string[]> JobLastLinesAsync(string remoteId, CancellationToken cancellationToken)
        {
            var envelope = await WithClientAsync((client, ct) => client.GetJobLogAsync(remoteId, ct), cancellationToken).ConfigureAwait(false);
            return envelope is { Success: true, Response: { } log } ? log.Lines : throw new HttpRequestException($"{Name} did not give the log of {remoteId}: {envelope.Error}");
        }

        public async Task<JobRow?> FindJobAsync(string remoteId, CancellationToken cancellationToken)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(HistoryBudget);
            using var client = file.Connect(Endpoint, grant.Token, grant.Name);
            try
            {
                await using var events = await client.OpenEventsAsync(since: null, stream: null, budget.Token, scope: SnapshotScopes.InPlay, client: ClientKinds.Peer).ConfigureAwait(false);
                KeepHint();
                if (await events.ReadAsync(budget.Token).ConfigureAwait(false) is not SnapshotEvent)
                {
                    throw new IOException($"{Name}'s stream did not start with a snapshot");
                }
                await events.AskHistoryAsync(budget.Token).ConfigureAwait(false);
                while (await events.ReadAsync(budget.Token).ConfigureAwait(false) is { } next)
                {
                    if (next is SnapshotHistoryEvent page)
                    {
                        if (page.Jobs.FirstOrDefault(j => j.Id == remoteId) is { } found)
                        {
                            return found;
                        }
                        if (page.Last)
                        {
                            return null;
                        }
                    }
                }
                return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{Name} did not give its history within {HistoryBudget.TotalSeconds:0} s");
            }
        }

        public async Task<RepoGitHubRead[]?> RepoGitHubReadsAsync(IReadOnlyCollection<string> repos, CancellationToken cancellationToken)
        {
            var envelope = await WithClientAsync((client, ct) => client.GetRepoGitHubReadsAsync(repos, ct), cancellationToken).ConfigureAwait(false);
            return envelope switch
            {
                { Success: true, Response: { } reads } => reads,
                { StatusCode: 404 or 401 or 403 } => null,
                _ => throw new HttpRequestException($"{Name} did not give its GitHub reads: {envelope.Error}"),
            };
        }

        public async Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            var allowed = command.Verb == Verbs.ReceiveFlight ? HandOverBudget : WriteBudget;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(allowed);
            using var client = file.Connect(Endpoint, grant.Token, grant.Name);
            ResponseEnvelope<CommandResult> envelope;
            try
            {
                envelope = await client.SendAsync(command, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The handler's own connect timeout (5 s) is a cancellation with a TimeoutException inside, before the budget fired: never connected.
                throw budget.IsCancellationRequested && !PeerCommands.IsNeverDelivered(ex)
                    ? new PeerAnswerLateException(Name, allowed)
                    : new PeerNeverDeliveredException(Name, "connection timed out", ex);
            }
            catch (Exception ex) when (ex is not PeerNeverDeliveredException && PeerCommands.IsNeverDelivered(ex))
            {
                throw new PeerNeverDeliveredException(Name, ex.Message, ex);
            }
            KeepHint();
            if (envelope.StatusCode is 401 or 403)
            {
                // It is the node that proved its key that refuses, and nothing else is tried.
                return new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Seq = 0, Ok = false, Error = NodeClient.RefusedHeldGrant(Name) };
            }
            return envelope.Response ?? throw new PeerRefusedException($"{Name} refused {command.Verb}: {envelope.Error}");
        }

        private async Task<T> WithClientAsync<T>(Func<NodeClient, CancellationToken, Task<T>> read, CancellationToken cancellationToken, TimeSpan? limit = null)
        {
            var allowed = limit ?? ReadBudget;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(allowed);
            using var client = file.Connect(Endpoint, grant.Token, grant.Name);
            T answer;
            try
            {
                answer = await read(client, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{Name} did not answer within {allowed.TotalSeconds:0} s");
            }
            KeepHint();
            return answer;
        }

        /// <summary>The peer answered at <see cref="Endpoint"/>: that is its hint from now on, when the entry was not already there.</summary>
        private void KeepHint()
        {
            // An SSH forward is a loopback address on this machine only: a node that was paired at an address of its own keeps that one as the hint.
            if (viaForward || string.Equals(grant.Address, Endpoint, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            try
            {
                file.Update(entries =>
                {
                    var at = entries.FindIndex(e => string.Equals(e.Name, grant.Name, StringComparison.OrdinalIgnoreCase) && e.Token == grant.Token);
                    if (at < 0 || string.Equals(entries[at].Address, Endpoint, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    entries[at] = entries[at] with { Address = Endpoint };
                    return true;
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A hint that cannot be written is a hint lost: the node is heard again next time.
            }
        }
    }
}
