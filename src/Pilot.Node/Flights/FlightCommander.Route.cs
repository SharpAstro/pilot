using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class FlightCommander
{
    /// <summary>A flight a peer node flies, as a refusal names it.</summary>
    public sealed record PeerFlight(string Node, string Code);

    /// <summary>How long the peers have, all at once, to say what they fly before they count as not flying it (an unreachable peer never blocks).</summary>
    public static readonly TimeSpan PeerBudget = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The not-landed flight a granted, reachable peer flies on this repo for <paramref name="item"/> (when given) or on
    /// <paramref name="branch"/>, else null. The repo is matched by its GitHub remote, as the paths are each machine's own.
    /// A peer that cannot be reached, refuses the grant or is too slow is taken as flying nothing.
    /// </summary>
    public async Task<PeerFlight?> FlownByPeerAsync(string repoPath, WorkItem? item, string branch, CancellationToken cancellationToken)
    {
        var peers = Fleet?.Peers() ?? [];
        var gitHub = RepoCatalog.GitHubOf(Path.Combine(repoPath, ".git"));
        if (peers.Count == 0 || gitHub is null)
        {
            return null;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(PeerBudget);
        // By the word of a machine of the fleet only (IFleetPeer.InFleet): one that is commanded from here could else hold up any flight by saying that it flies it. Where such a one flies an issue, the issue's label says so.
        var found = await Task.WhenAll(peers.Where(p => p.HasGrant && p.InFleet).Select(p => PeerFlightAsync(p, gitHub, item, branch, budget.Token)));
        return found.FirstOrDefault(f => f is not null);
    }

    private static async Task<PeerFlight?> PeerFlightAsync(IFleetPeer peer, string gitHub, WorkItem? item, string branch, CancellationToken cancellationToken)
    {
        try
        {
            if (await peer.ReposAsync(cancellationToken) is not { } repos
                || repos.FirstOrDefault(r => string.Equals(r.GitHub, gitHub, StringComparison.OrdinalIgnoreCase))?.Path is not { } checkout)
            {
                return null;
            }
            var load = await peer.LoadAsync(cancellationToken);
            var flies = load.Flights.FirstOrDefault(f => f.State != FlightState.Landed
                && SamePath(f.RepoPath, checkout)
                && (string.Equals(f.Branch, branch, StringComparison.OrdinalIgnoreCase) || (item is { } i && f.Tracker == i.Tracker && f.Issue == i.Id)));
            if (flies is null)
            {
                return null;
            }
            var info = await peer.NodeAsync(cancellationToken);
            return new PeerFlight(info.MachinePrefix.Length > 0 ? info.MachinePrefix : peer.Name, flies.Code);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException or System.Net.WebSockets.WebSocketException)
        {
            return null;
        }
    }

    internal static bool SamePath(string a, string b) =>
        string.Equals(a.Replace('\\', '/').TrimEnd('/'), b.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The node code another node's label on <paramref name="item"/> names, or null when it has none (this node's own is no other's).</summary>
    private async Task<string?> OtherNodeOfAsync(string repoPath, WorkItem item, CancellationToken cancellationToken)
    {
        if (Trackers?.Of(item.Tracker) is not { } tracker)
        {
            return null;
        }
        return OtherNodeIn(await tracker.LabelsAsync(repoPath, item.Id, cancellationToken));
    }

    /// <summary>The node code another node's label among <paramref name="labels"/> names, or null when there is none.</summary>
    private string? OtherNodeIn(IEnumerable<string> labels) =>
        labels.Select(PilotMarks.NodeOf).FirstOrDefault(n => n is not null && !string.Equals(n, Machine, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A create-flight this node does not take itself (<paramref name="localReason"/>: it is in maintenance, lacks what the flight needs, has a taint the flight does not
    /// tolerate, or <c>--on</c> names another node) made on the best willing node of the fleet instead (<see cref="FleetChoice"/>), or on the one <c>--on</c> names, judged alone,
    /// through that node's own create-flight with its own checkout of the repo. The one path for maintenance and for placement (#255). Says where it went on a Handled card
    /// and in the result's way; with none willing, refuses naming each node and why it did not qualify. <c>On</c> is the node that made it.
    /// </summary>
    private async Task<(string Code, string Way, string On)> RouteAsync(string[] args, CommandRequest command, WorkItem item, PlacementPlan plan, string localReason, CancellationToken cancellationToken)
    {
        var onSelf = plan.On is { } named && string.Equals(named, Machine, StringComparison.OrdinalIgnoreCase);
        // A flight with no needs is still sent on past a taint it does not tolerate, and then carries --placed-from so the receiver never sends it on again.
        var carries = plan.Placed || localReason.StartsWith(FleetChoice.Tainted, StringComparison.Ordinal);
        var maintenanceOnly = !carries;
        // The refusal's lead: a plain maintenance route says so, as it always has; a placed one says what no node has, or no willing node has when a node
        // that has it did not take it for a reason of its own (FleetChoice.NeedsLead), and each node's reason follows.
        var local = maintenanceOnly || plan.On is not null ? null : $"{Machine}: {localReason}";
        string Refusal(IEnumerable<string> why, string advice, IEnumerable<FleetVerdict> judged)
        {
            var said = string.Join("; ", local is null ? why : why.Prepend(local));
            var tail = advice.Length > 0 ? ". " + advice : "";
            return maintenanceOnly ? $"{Machine} is in maintenance: it takes no new flights, and no node of the fleet takes it either: {said}{tail}"
                : plan.On is { } on ? $"{Verbs.OnFlag} {on}: {said}{tail}"
                : FleetChoice.NeedsLead(plan.NeedTexts, judged.Select(v => v.Reason).Prepend(localReason)) is { } lead ? $"{lead}: {said}{tail}"
                : $"no node takes this flight: {said}{tail}";
        }
        if (onSelf)
        {
            throw new FlightException($"{Verbs.OnFlag} {Machine}: {Machine} {localReason}, so it takes no new flights");
        }
        // A person waits on this command: an away peer is asked once rather than skipped (#1890).
        var peers = Fleet?.PeersAsking() ?? [];
        if (peers.Count == 0)
        {
            // An --on naming another node of no fleet says so, as a move to a named node does, not a bare "--on DE1: " with nothing after it.
            throw new FlightException(maintenanceOnly ? $"{Machine} is in maintenance: it takes no new flights"
                : plan.On is { } onNode ? $"{Verbs.OnFlag} {onNode}: no such node among the fleet (this node knows no other node)"
                : Refusal([], "", []));
        }

        // The repo is found on another node by its GitHub remote: the paths are each machine's own.
        var path = RepoByName.PathOf(command.Target[Verbs.RepoTargetPrefix.Length..], Repos);
        var repoPath = await planes.MainCheckoutAsync(path, cancellationToken);
        var gitHub = repoPath is null ? null : RepoCatalog.GitHubOf(Path.Combine(repoPath, ".git"));
        var now = time.GetUtcNow();
        var facts = await Task.WhenAll(peers.Select(p => ReadPeerAsync(p, gitHub, now, cancellationToken, (Fleet as PresenceFleet)?.Presence)));
        // --on names one node and is judged alone.
        var judged = plan.On is { } only ? facts.Where(f => string.Equals(f.Facts.Name, only, StringComparison.OrdinalIgnoreCase) || string.Equals(f.Peer.Name, only, StringComparison.OrdinalIgnoreCase)).ToArray() : facts;
        if (judged.Length == 0)
        {
            throw new FlightException($"{Verbs.OnFlag} {plan.On}: no such node among {string.Join(", ", facts.Select(f => f.Facts.Name))}");
        }
        var ask = maintenanceOnly ? FleetAsk.None : new FleetAsk(plan.Needs, carries, OverTaints: plan.On is not null);
        var verdicts = FleetChoice.Judge(judged.Select(f => f.Facts), gitHub, ask);
        var refused = new List<string>();
        foreach (var verdict in verdicts.Where(v => v.Reason is null))
        {
            var peer = judged.Single(f => ReferenceEquals(f.Facts, verdict.Facts)).Peer;
            if (verdict.Facts.Checkout is not { } checkout)
            {
                continue;
            }
            // A peer below the wire that takes --after would read it as title words and make a flight that waits for nothing.
            if (args.Any(a => a.StartsWith(Verbs.AfterFlag + "=", StringComparison.Ordinal))
                && verdict.Facts.WireVersion is { } wire && wire < Pilot.Commands.AfterFlagWire.MinWire)
            {
                refused.Add($"{verdict.Name}: runs an older pilot (wire {wire}, --after needs {Pilot.Commands.AfterFlagWire.MinWire}) that would take --after as title words and make a flight that waits for nothing: update the node first");
                continue;
            }
            PeerOutcome outcome;
            {
                // The item resolved here is sent explicitly (sc-N or #N), so the peer's own repo-trackers cannot read it differently.
                // A placed create carries its needs and its source, and --on=<that node> only when the person gave --on: the peer records the placement with this
                // node as where it was asked, never routes it again, and judges its own labels and taints against the needs, its taints tolerated over only by
                // that --on (RoutedReason), never by this node's word that it looked fine from here.
                string[] placement = !carries ? [] :
                [
                    .. plan.On is not null ? [$"{Verbs.OnFlag}={verdict.Name}"] : Array.Empty<string>(),
                    .. plan.NeedTexts.Select(n => $"{Verbs.NeedsFlag}={n}"),
                    $"{Verbs.PlacedFromFlag}={Machine}",
                    .. plan.Placed ? [$"{Verbs.PlacedByFlag}={plan.Source ?? FlightPlacement.NeedsOption}"] : Array.Empty<string>(),
                ];
                string[] sent = [item.Display, .. args.Skip(1), .. placement];
                outcome = await PeerCommands.SendAsync(peer, command with { Target = Verbs.RepoTarget(checkout), Args = sent }, cancellationToken);
            }
            switch (outcome)
            {
                case PeerOutcome.NotConnected notConnected:
                    refused.Add($"{verdict.Name}: unreachable ({notConnected.Why})");
                    continue;
                case PeerOutcome.Silent silent:
                    // The peer took it and may have made the flight: no other node is sent the create.
                    throw new FlightException(PeerCommands.SilentSentence(verdict.Name, command.Verb, silent.Waited));
                case PeerOutcome.Answered { Result: { Ok: true, Waiting: { Length: > 0 } waiting } }:
                    throw new FlightException($"{verdict.Name} took {command.Verb} and is still making it ({waiting}): it may yet make the flight; pilot status --node {verdict.Name} shows whether it did");
            }
            var result = ((PeerOutcome.Answered)outcome).Result;
            if (result is not { Ok: true, Made: { Length: > 0 } code })
            {
                refused.Add($"{verdict.Name}: refused it ({result.Error ?? "it made no flight"})");
                continue;
            }
            var why = plan.On is not null ? $"placed there by {Verbs.OnFlag}" : LocalSaid(localReason);
            var way = $"{code} is flying on {verdict.Name}: {why}";
            state.RaiseCard(CardBin.Handled, RoutedKind, Verbs.NodeTarget, way,
                $"{(plan.On is not null ? $"{Verbs.OnFlag} {verdict.Name} was given, so" : $"{LocalSaid(localReason)}, so")} {item.Noun} of {gitHub ?? path} went to {verdict.Name}, which has {checkout}"
                + (plan.Needs.Count > 0 ? $" (needs {string.Join(", ", plan.NeedTexts)})" : ""));
            return (code, way, verdict.Name);
        }

        var reasons = verdicts.Where(v => v.Reason is not null).Select(v => v.Said).OfType<string>().Concat(refused);
        throw new FlightException(Refusal(reasons, FleetChoice.Advice(verdicts, gitHub, ask), verdicts));
    }

    /// <summary>The peer's facts as far as they can be read: a peer that cannot be reached, or refuses the grant held for it, is judged for that.</summary>
    internal static async Task<(IFleetPeer Peer, FleetPeerFacts Facts)> ReadPeerAsync(IFleetPeer peer, string? gitHub, DateTimeOffset now, CancellationToken cancellationToken, PeerPresence? presence = null)
    {
        if (!peer.HasGrant)
        {
            return (peer, new FleetPeerFacts(peer.Name, Reached: false, Granted: false, false, false, null, null, 0));
        }
        var name = peer.Name;
        try
        {
            var info = await peer.NodeAsync(cancellationToken);
            name = info.MachinePrefix.Length > 0 ? info.MachinePrefix : peer.Name;
            if (await peer.ReposAsync(cancellationToken) is not { } repos)
            {
                return (peer, new FleetPeerFacts(name, Reached: true, Granted: false, info.Maintenance, info.AcceptsFleetFlights, null, null, 0, WireVersion: info.WireVersion, Labels: info.Labels, Taints: info.Taints));
            }
            var load = await peer.LoadAsync(cancellationToken);
            var checkout = gitHub is null ? null : repos.FirstOrDefault(r => string.Equals(r.GitHub, gitHub, StringComparison.OrdinalIgnoreCase))?.Path;
            return (peer, new FleetPeerFacts(name, Reached: true, Granted: true, info.Maintenance, info.AcceptsFleetFlights, checkout,
                FleetChoice.HeadroomOf(load.Usage, now), load.Flights.Count(f => f.State == FlightState.Flying), load.Usage?.Account?.Email, info.WireVersion, Labels: info.Labels, Taints: info.Taints));
        }
        catch (NotPairedException)
        {
            return (peer, new FleetPeerFacts(name, Reached: true, Granted: false, false, false, null, null, 0));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or System.Net.WebSockets.WebSocketException)
        {
            var failure = presence?.FailureOf(peer.Name);
            return (peer, new FleetPeerFacts(name, Reached: false, Granted: true, false, false, null, null, 0,
                FailingSince: failure?.Since, LastAsked: failure?.LastAsked, Error: FleetAdmission.FirstLine(ex.Message)));
        }
    }
}
