using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class FlightCommander
{
    private RepoNeedsCache? _needsCache;

    /// <summary>What a create-flight says about where it goes, taken out of its arguments (#255).</summary>
    /// <param name="On">The node named with <c>--on</c>; null when none.</param>
    /// <param name="Needs">The needs given with <c>--needs</c>; none when none.</param>
    /// <param name="PlacedFrom">Set by a node that routed the create here: the node it was first asked on.</param>
    /// <param name="PlacedBy">Set by a node that routed the create here: what gave it its needs.</param>
    private sealed record PlacementArgs(string? On, IReadOnlyList<NodeLabels.Need> Needs, string? PlacedFrom, string? PlacedBy)
    {
        public bool Routed => PlacedFrom is not null;
    }

    private static string? FlagValue(string[] args, string flag) =>
        args.FirstOrDefault(a => a.StartsWith(flag + "=", StringComparison.Ordinal)) is { } found ? found[(flag.Length + 1)..].Trim() : null;

    /// <summary>The placement arguments and the arguments without them, so they are never read as title words.</summary>
    private static (PlacementArgs Placement, string[] Others) TakePlacement(string[] args)
    {
        var on = FlagValue(args, Verbs.OnFlag);
        if (on is { Length: 0 })
        {
            throw new FlightException($"{Verbs.OnFlag} takes the name of a node, as in {Verbs.OnFlag} DE1");
        }
        var needs = new List<NodeLabels.Need>();
        foreach (var arg in args.Where(a => a.StartsWith(Verbs.NeedsFlag + "=", StringComparison.Ordinal)))
        {
            if (!NodeLabels.TryParseNeed(arg[(Verbs.NeedsFlag.Length + 1)..], out var need, out var error))
            {
                throw new FlightException($"{Verbs.NeedsFlag}: {error}");
            }
            needs.Add(need);
        }
        var placed = new PlacementArgs(on, needs, FlagValue(args, Verbs.PlacedFromFlag) is { Length: > 0 } from ? from : null, FlagValue(args, Verbs.PlacedByFlag) is { Length: > 0 } by ? by : null);
        string[] flags = [Verbs.OnFlag, Verbs.NeedsFlag, Verbs.PlacedFromFlag, Verbs.PlacedByFlag];
        return (placed, [.. args.Where(a => !flags.Any(f => a.StartsWith(f + "=", StringComparison.Ordinal)))]);
    }

    /// <summary>
    /// What the flight needs and what said so: <c>--needs</c> when given (it replaces the rest, as does <c>--on</c> alone, which names the node and so needs nothing of it), else the
    /// repo's <c>pilot-needs</c> property and the item's <c>pilot needs:</c> labels (<paramref name="labels"/>, read once by create). A routed create carries its needs and says by what.
    /// <c>Unread</c> is what could not be read (the property, when GitHub did not answer) or was left out (a need that does not parse): the create says it in its reply
    /// and on a card (<see cref="SayUnread"/>), so a flight made with fewer needs than it has is never made silently.
    /// </summary>
    private async Task<(IReadOnlyList<NodeLabels.Need> Needs, string? Source, IReadOnlyList<string> Unread)> NeedsOfAsync(PlacementArgs placed, string? repoPath, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        if (placed.Routed || placed.Needs.Count > 0 || placed.On is not null)
        {
            var source = placed.Routed ? placed.PlacedBy : placed.On is not null ? FlightPlacement.OnOption : FlightPlacement.NeedsOption;
            return (placed.Needs, placed.Needs.Count > 0 || placed.On is not null ? source : null, []);
        }
        var warnings = new List<string>();
        IReadOnlyList<NodeLabels.Need> property = [];
        if (_needsCache is null && github is not null)
        {
            _needsCache = new RepoNeedsCache(github, time);
        }
        if (_needsCache is { } cache && repoPath is not null && RepoCatalog.GitHubOf(Path.Combine(repoPath, ".git")) is { } gitHub)
        {
            property = await cache.NeedsAsync(gitHub, warnings, cancellationToken);
        }
        var fromLabels = new List<NodeLabels.Need>();
        foreach (var text in labels.Select(PilotMarks.NeedOf).OfType<string>())
        {
            if (NodeLabels.TryParseNeed(text, out var need, out var error))
            {
                fromLabels.Add(need);
            }
            else
            {
                warnings.Add($"the issue label '{PilotMarks.NeedsLabelPrefix}{text}' is left out: {error}");
            }
        }
        foreach (var warning in warnings)
        {
            Error.WriteLine($"create-flight: {warning}");
        }
        var needs = property.Concat(fromLabels).DistinctBy(n => n.ToString(), StringComparer.Ordinal).ToList();
        var sources = new List<string>();
        if (property.Count > 0)
        {
            sources.Add(FlightPlacement.RepoProperty);
        }
        if (fromLabels.Count > 0)
        {
            sources.Add(FlightPlacement.IssueLabel);
        }
        return (needs, sources.Count == 0 ? null : string.Join(", ", sources), warnings);
    }

    /// <summary>
    /// What a create could not read of the flight's needs (#255), said where the person looks: the words of the create's reply, which this returns, and a card.
    /// A flight made here gets a For-you card on it that offers to withdraw it, while it has done no work, so it can be made again with <c>--needs</c>; one made
    /// on another node gets a Handled line here, as that node holds it. Null when everything was read.
    /// </summary>
    private string? SayUnread(string code, string? madeOn, IReadOnlyList<string> unread)
    {
        if (unread.Count == 0)
        {
            return null;
        }
        var said = $"{code} was made without all its needs: {string.Join("; ", unread)}";
        // The title stays short (a card's title is cut past its length): what went wrong, the whole of it in the body.
        var why = unread.Any(RepoNeedsCache.IsUnread) ? $"{RepoNeeds.PropertyName} could not be read" : "a need did not parse";
        if (madeOn is null)
        {
            state.RaiseCard(CardBin.ForYou, NeedsUnreadKind, Verbs.FlightTarget(code), $"{code} was made without all its needs: {why}",
                $"{said}.\n\nIts placement says only the needs that were read, so it may fly on a node that lacks one. If it needs one, make it again with --needs once it is withdrawn, or move it to a node that has it: pilot flight move {code} <node>.",
                [
                    new CardChoice { Label = $"Withdraw {code}", Verb = Verbs.WithdrawFlight, Target = Verbs.FlightTarget(code), Args = ["made without all its needs, to be made again with --needs"] },
                    new CardChoice { Label = "Keep it as made", Verb = Verbs.Dismiss, Target = "" },
                ]);
        }
        else
        {
            state.RaiseCard(CardBin.Handled, NeedsUnreadKind, Verbs.NodeTarget, $"{code} went to {madeOn} without all its needs: {why}",
                $"{said}.\n\n{madeOn} flies it and holds its placement. If it needs one, move it there: pilot flight move {code} <node>, on {madeOn}.");
        }
        return said;
    }

    /// <summary>How a create-flight is placed, resolved before anything is made.</summary>
    /// <param name="Needs">What the flight needs of its node.</param>
    /// <param name="Source">What gave the placement; null when there is none.</param>
    /// <param name="On">The node named with <c>--on</c>; null when none.</param>
    private sealed record PlacementPlan(IReadOnlyList<NodeLabels.Need> Needs, string? Source, string? On)
    {
        /// <summary>Whether the flight is placed at all: with <c>--on</c> or needs.</summary>
        public bool Placed => On is not null || Needs.Count > 0;

        /// <summary>The needs as the words a refusal and a placement say.</summary>
        public string[] NeedTexts => [.. Needs.Select(n => n.ToString())];

        public FleetAsk Ask => new(Needs, Placed, OverTaints: On is not null);
    }

    /// <summary>The line a person reads for why this node does not take the flight itself: <c>SE1 is in maintenance</c>, <c>SE1 has no label gpu</c>.</summary>
    private string LocalSaid(string reason) =>
        reason.StartsWith(FleetChoice.NoLabel, StringComparison.Ordinal) ? $"{Machine} has {reason}"
        : reason.StartsWith(FleetChoice.Tainted, StringComparison.Ordinal) ? $"{Machine} is {reason}"
        : reason == "in maintenance" ? $"{Machine} is in maintenance"
        : $"{Machine} {reason}";

    /// <summary>Why this node does not take a flight with <paramref name="plan"/> itself, or null when it does. Maintenance first, then what it lacks, then its taints.</summary>
    private string? LocalReason(PlacementPlan plan) =>
        Models.Maintenance ? "in maintenance" : FleetChoice.NodeFit(plan.Ask, Models.Labels, Models.Taints);

    /// <summary>
    /// Why this node refuses a create another node routed to it, or null when it takes it. This node is the authority on its own labels and taints, and judges
    /// a routed create as it would one made on it: maintenance, then what it lacks, then its taints. Only <c>--on</c> naming this node takes it over its taints:
    /// the person's own flag, carried as they gave it (a create placed by its needs carries none), the same word a create asked here would carry.
    /// <c>--placed-by</c> is provenance only and tolerates nothing. An <c>--on</c> naming another node is refused, as a routed create is never routed again.
    /// </summary>
    private string? RoutedReason(PlacementPlan plan) =>
        plan.On is { } on && !string.Equals(on, Machine, StringComparison.OrdinalIgnoreCase) ? $"{Verbs.OnFlag} names {on}" : LocalReason(plan);

    private FlightPlacement? PlacementOf(PlacementPlan plan, PlacementArgs placed) =>
        plan.Placed && plan.Source is { } source
            ? new FlightPlacement { Node = Machine, Needs = plan.NeedTexts, Source = source, From = placed.PlacedFrom, At = time.GetUtcNow() }
            : null;
}
