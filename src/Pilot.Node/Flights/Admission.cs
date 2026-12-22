using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>Where a flight is, as far as admission cares: whether it holds its repo and whether it wants to start.</summary>
public enum AdmissionPhase
{
    /// <summary>It waits for flights or packages it connects from; nothing runs.</summary>
    Held,

    /// <summary>Its plane is ready and nothing waits for it but admission: it wants to start.</summary>
    Ready,

    /// <summary>A leg flies (its worker Idle included), its planner has not said its plan, a fixer works, or a start of it is out. A session whose step is over (a done leg's worker, a validator, a planner past its plan) does not make it Flying (#1521), nor does a planner that waits on an open overlap card (#2083): see <see cref="AdmissionPhases"/>.</summary>
    Flying,

    /// <summary>Its PR is under review: its reviewer is reviewing, or its start is out. A reviewer past its verdict does not (#1521).</summary>
    InReview,

    /// <summary>A fixer works on its PR.</summary>
    Fixing,

    /// <summary>Its PR only waits for CI.</summary>
    CiWait,

    /// <summary>Its PR only waits in the merge queue.</summary>
    MergeQueue,

    Landed,
}

/// <summary>What a wait edge is.</summary>
public enum WaitKind
{
    /// <summary>It waits for the flight to land (<c>connect</c>).</summary>
    Connection,

    /// <summary>It waits for a flight another node flies.</summary>
    PeerConnection,

    /// <summary>It waits for the flight's package to reach nuget.org.</summary>
    Package,

    /// <summary>It waits for the flight it was folded into.</summary>
    Fold,
}

/// <summary>The kind of session that asks to start.</summary>
public enum AdmissionRole
{
    Worker,
    Planner,
    Fixer,
    Reviewer,
}

/// <summary>A session in the air anywhere in the fleet. A meta session (the watchtower, an assistant) is not counted.</summary>
public sealed record FleetSession(string Node, string Label, string? Model, bool Meta = false)
{
    /// <summary>What names the session across nodes and across a claim and the session that follows it (<c>worker:PIL1</c>); the label when none is given.</summary>
    public string Identity { get; init; } = "";

    /// <summary>Its role, where the node knows it: reviewers and fixers count against the review limit (#912); null for a peer's.</summary>
    public AdmissionRole? Role { get; init; }

    /// <summary>For an Idle session counted only because it has work pending (<c>idle, job j12 running</c>); null for any other. Never part of the key.</summary>
    public string? Note { get; init; }

    internal string Key => Identity.Length > 0 ? Node.ToUpperInvariant() + "/" + Identity : Node.ToUpperInvariant() + "/" + Label;
}

/// <summary>A flight another flight waits for: the node that flies it, its code, and what the wait is.</summary>
public sealed record FlightWait(string Node, string Code, WaitKind Kind);

/// <summary>One flight on one node, a node of the wait-for graph.</summary>
public sealed record FleetFlight(string Node, string Code, string Repo, AdmissionPhase Phase)
{
    /// <summary>What it waits for: connections, peer connections, package waits and folds.</summary>
    public IReadOnlyList<FlightWait> Waits { get; init; } = [];

    /// <summary>Marked <c>pilot: priority</c>: it bypasses the Opus cap and the repo hold, and still counts in the Opus figure.</summary>
    public bool Priority { get; init; }

    /// <summary>The issue's Priority field, where the repo has it; the label counts as High where it does not. Orders the queue before the dependents rule and age.</summary>
    public IssuePriority? Level { get; init; }

    /// <summary>The person's place inside its level while it counts (<see cref="QueueOrder.LiveRank"/>, pilot #260); null for none. Orders the queue after the Level and before the dependents rule.</summary>
    public int? Place { get; init; }

    /// <summary>Its legs are all done and its PR waits only for its review to start (#1521): it goes before a flight whose next step is a leg, a go-around or a planner, after the Level and the dependents rule.</summary>
    public bool ReviewNext { get; init; }

    /// <summary>When it was made, to order flights otherwise equal; unknown goes last.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Whether it holds its repo when that differs from its phase (a held flight whose plane is up).</summary>
    public bool? Holds { get; init; }

    /// <summary>It holds its repo only by its planner (no flying leg, reviewer or fixer), so a wait behind it says that and not that a leg flies (#2083).</summary>
    public bool ByPlannerOnly { get; init; }

    /// <summary>A leg flying, a planner planning, a PR in review or being fixed holds the repo; a PR only waiting on CI or the merge queue does not, and neither does a flight whose only live sessions belong to steps that are over (#1521) or whose planner waits on an open overlap card (#2083).</summary>
    public bool HoldsRepo => Holds ?? Phase is AdmissionPhase.Flying or AdmissionPhase.InReview or AdmissionPhase.Fixing;

    internal string Key => Admission.KeyOf(Node, Code);
}

/// <summary>The fleet as admission sees it.</summary>
public sealed record AdmissionInput(IReadOnlyList<FleetSession> Sessions, IReadOnlyList<FleetFlight> Flights, int OpusCap, bool OneFlightPerRepo)
{
    /// <summary>The most reviewers and fixers of this node at once (#912); 0 for no limit.</summary>
    public int ReviewLimit { get; init; }

    /// <summary>The machine's free memory now, in bytes; null when it was not read (a test, a peer's view).</summary>
    public long? FreeMemory { get; init; }

    /// <summary>The free memory a start needs: under it, nothing starts (#912: five reviewers and four fixers took SE1 to 0.4 GB free).</summary>
    public long MemoryFloor { get; init; }
}

/// <summary>A session that asks to start. <paramref name="Flight"/> is null for one that belongs to no flight (the review of a bare PR).</summary>
public sealed record AdmissionRequest(AdmissionRole Role, string? Model, string? Node = null, string? Flight = null);

/// <summary>What admission says to a start.</summary>
public abstract record AdmissionDecision
{
    /// <summary>It may start now.</summary>
    /// <param name="Note">What is worth saying of the start though it goes (<c>peers not counted: DE1 (unreachable)</c>); null when nothing.</param>
    public sealed record Admit(string? Note = null) : AdmissionDecision;

    /// <summary>It waits, for <paramref name="Why"/>, and asks again later. <paramref name="Behind"/> names who the wait is behind (the flight that holds the repo or goes first on it, <c>TIA2 on SE1</c> for a peer's; the flights or labels of the Opus sessions counted); null where no one is (memory, a review slot).</summary>
    public sealed record Wait(string Why, string? Behind = null) : AdmissionDecision;

    /// <summary>It may start though its repo is held, as that breaks a wait-for cycle; <paramref name="Card"/> says so for the controller.</summary>
    public sealed record AdmitToBreakCycle(string Card) : AdmissionDecision;
}

/// <summary>
/// Whether a worker, planner, fixer or reviewer may start now, over a fleet graph: the fleet-wide cap of Opus sessions, the
/// one-flight-per-repo mode (with the deadlock walk it needs) and priority flights. Pure: the caller reads the fleet, asks, and
/// acts on the answer.
/// </summary>
public static class Admission
{
    internal static string KeyOf(string node, string code) => node.ToUpperInvariant() + "/" + code.ToUpperInvariant();

    /// <summary>Whether a session on <paramref name="model"/> is an Opus one: none (or unset) leaves it to Claude Code's default, which is Opus today.</summary>
    public static bool IsOpus(string? model) =>
        string.IsNullOrWhiteSpace(model) || model.Equals(RoleModels.NoneValue, StringComparison.OrdinalIgnoreCase)
        || model.Equals("default", StringComparison.OrdinalIgnoreCase) || model.Contains("opus", StringComparison.OrdinalIgnoreCase);

    public static AdmissionDecision Decide(AdmissionInput input, AdmissionRequest request)
    {
        var flight = request.Flight is { } code
            ? input.Flights.FirstOrDefault(f => f.Code.Equals(code, StringComparison.OrdinalIgnoreCase) && (request.Node is null || f.Node.Equals(request.Node, StringComparison.OrdinalIgnoreCase)))
            : null;
        if (flight?.Priority == true)
        {
            return new AdmissionDecision.Admit();
        }
        // The gates in order: the first that waits decides, and a cycle the repo's gate breaks admits once every later gate lets it by.
        string? card = null;
        foreach (var gate in Gates)
        {
            switch (gate(input, request, flight))
            {
                case AdmissionDecision.Wait wait:
                    return wait;
                case AdmissionDecision.AdmitToBreakCycle breaking:
                    card ??= breaking.Card;
                    break;
            }
        }
        return card is null ? new AdmissionDecision.Admit() : new AdmissionDecision.AdmitToBreakCycle(card);
    }

    /// <summary>
    /// What a start waits for, as one ordered list (#937: the repo hold, the one-holder rule, the memory floor, the review limit and the Opus
    /// cap were separate branches of <see cref="Decide"/>). Each gate answers a wait, a cycle to break (the repo's), or null to let the start
    /// by; a new gate is one line here and one method, and the order is the order a start is told why it waits.
    /// </summary>
    private static readonly Func<AdmissionInput, AdmissionRequest, FleetFlight?, AdmissionDecision?>[] Gates =
    [
        FirstHolderGate,
        RepoGate,
        MemoryGate,
        ReviewSlotGate,
        OpusGate,
    ];

    // Several flights that each hold the repo already (released from a hold together, each with a leg done): one flight per repo
    // means one of them, the first in the queue's order, and the others wait for it. Each was admitted as a holder before, so
    // five pilot flights flew at once with the mode on (SE1, 2026-11-09). A deterministic order, so two holders never wait on
    // each other.
    private static AdmissionDecision? FirstHolderGate(AdmissionInput input, AdmissionRequest request, FleetFlight? flight) =>
        input.OneFlightPerRepo && flight is not null && flight.HoldsRepo && flight.Phase != AdmissionPhase.Landed
        && FirstHolder(input, flight) is { } first && first.Key != flight.Key
            ? new AdmissionDecision.Wait(AdmissionReasons.BuildRepoFirst(flight.Repo, Name(first, flight), HoldsBecause(first)), Name(first, flight))
            : null;

    // A flight that does not hold its repo yet waits for the one that does, or is let by to break a cycle of waits.
    private static AdmissionDecision? RepoGate(AdmissionInput input, AdmissionRequest request, FleetFlight? flight) =>
        input.OneFlightPerRepo && flight is not null && !flight.HoldsRepo && flight.Phase != AdmissionPhase.Landed
            ? RepoVerdict(input, flight)
            : null;

    // A starved machine takes on no other session: under the floor, a start waits until memory comes back (#912). Only while a
    // session of the node's runs, as the job queue's head starts whatever the memory: with none running, nothing of pilot's will
    // free any, and a browser eating the memory would park every flight for good (review of #934).
    private static AdmissionDecision? MemoryGate(AdmissionInput input, AdmissionRequest request, FleetFlight? flight) =>
        input.FreeMemory is { } free && free < input.MemoryFloor && input.Sessions.Any(s => !s.Meta)
            ? new AdmissionDecision.Wait(AdmissionReasons.BuildMemory(free / (1024.0 * 1024 * 1024), input.MemoryFloor / (1024.0 * 1024 * 1024)))
            : null;

    // Reviews and fixers wait in a queue: at most ReviewLimit at once, whatever their model, since each builds and tests in its own worktree (#912).
    private static AdmissionDecision? ReviewSlotGate(AdmissionInput input, AdmissionRequest request, FleetFlight? flight) =>
        request.Role is AdmissionRole.Reviewer or AdmissionRole.Fixer && input.ReviewLimit > 0
        && input.Sessions.Where(s => !s.Meta && s.Role is AdmissionRole.Reviewer or AdmissionRole.Fixer).DistinctBy(s => s.Key).ToArray() is { } reviewing
        && reviewing.Length >= input.ReviewLimit
            ? new AdmissionDecision.Wait(AdmissionReasons.BuildReviewSlot(reviewing.Length, input.ReviewLimit, string.Join(", ", reviewing.Select(s => s.Label))))
            : null;

    private static AdmissionDecision? OpusGate(AdmissionInput input, AdmissionRequest request, FleetFlight? flight) =>
        IsOpus(request.Model) && input.OpusCap > 0
        && input.Sessions.Where(s => !s.Meta && IsOpus(s.Model)).DistinctBy(s => s.Key).ToArray() is { } opus && opus.Length >= input.OpusCap
            ? new AdmissionDecision.Wait(AdmissionReasons.BuildOpus(opus.Length, input.OpusCap, string.Join(", ", opus.Select(s => (s.Node.Equals(request.Node, StringComparison.OrdinalIgnoreCase) || request.Node is null ? s.Label : $"{s.Label} on {s.Node}") + (s.Note is null ? "" : $" ({s.Note})")))),
                string.Join(", ", opus.Select(s => OpusBehind(s, request)).Distinct()))
            : null;

    /// <summary>
    /// The flights of <paramref name="codes"/> (on <paramref name="node"/>) in the order admission would let them go: the ones the
    /// most others wait for first, then those whose only step left is their review (<see cref="FleetFlight.ReviewNext"/>, #1521), then the
    /// older, then by code. What a sweep takes its queued starts in.
    /// </summary>
    public static IReadOnlyList<string> Order(AdmissionInput input, string node, IEnumerable<string> codes)
    {
        var live = input.Flights.Where(f => f.Phase != AdmissionPhase.Landed).ToArray();
        var dependents = Dependents(live, live.ToDictionary(f => f.Key, StringComparer.Ordinal));
        var wanted = codes.ToArray();
        var flights = wanted.Select(c => input.Flights.FirstOrDefault(f => f.Node.Equals(node, StringComparison.OrdinalIgnoreCase) && f.Code.Equals(c, StringComparison.OrdinalIgnoreCase)))
            .OfType<FleetFlight>().OrderBy(f => f, Ranking(dependents)).Select(f => f.Code);
        return [.. flights.Concat(wanted.Where(c => !input.Flights.Any(f => f.Code.Equals(c, StringComparison.OrdinalIgnoreCase))))];
    }

    // Admit (null stands for it), a wait for the repo, or the break of a cycle.
    private static AdmissionDecision? RepoVerdict(AdmissionInput input, FleetFlight flight)
    {
        var live = input.Flights.Where(f => f.Phase != AdmissionPhase.Landed).ToArray();
        var byKey = live.ToDictionary(f => f.Key, StringComparer.Ordinal);
        var holders = live.Where(f => f.Key != flight.Key && f.HoldsRepo && SameRepo(f, flight)).ToArray();
        var dependents = Dependents(live, byKey);
        if (holders.Length > 0)
        {
            var edges = Edges(live, byKey);
            if (FindCycle(flight.Key, edges) is { } cycle)
            {
                var wanting = cycle.Select(e => byKey[e.From]).Where(f => WantsRepo(f) && !f.Priority).ToArray();
                // A held (not Ready) asking flight is not in the wanting set, and the set can be empty: nobody breaks it here. (A priority
                // asking flight never gets here, Decide admits it first; the priority flights missing from the set are the others.)
                var breaker = wanting.OrderBy(f => f, Ranking(dependents)).FirstOrDefault();
                if (breaker is null)
                {
                    return new AdmissionDecision.Wait(AdmissionReasons.BuildRepoHolds(flight.Repo, Name(holders[0], flight)), Name(holders[0], flight));
                }
                if (breaker.Key == flight.Key)
                {
                    return new AdmissionDecision.AdmitToBreakCycle(CardText(cycle, byKey, flight));
                }
                return new AdmissionDecision.Wait(AdmissionReasons.BuildRepoCycle(flight.Repo, Name(holders[0], flight), Name(breaker, flight)), Name(breaker, flight));
            }
            var holder = holders[0];
            return new AdmissionDecision.Wait(AdmissionReasons.BuildRepoHolds(flight.Repo, Name(holder, flight), HoldsBecause(holder)), Name(holder, flight));
        }
        // Nobody holds it: the ones others depend on go first, so a flight a held flight waits for is never behind it.
        var first = live.Where(f => SameRepo(f, flight) && WantsRepo(f) && !f.Priority && !f.HoldsRepo)
            .OrderBy(f => f, Ranking(dependents)).FirstOrDefault();
        // Nobody wants the repo (a held, not Ready, asking flight is not one, and a Ready priority flight is left out of the set): nobody
        // goes first, so there is no wait.
        if (first is not null && first.Key != flight.Key && Ranking(dependents).Compare(first, flight) < 0)
        {
            var count = dependents.GetValueOrDefault(first.Key);
            return new AdmissionDecision.Wait(AdmissionReasons.BuildTurn(flight.Repo, Name(first, flight), count, first.ReviewNext), Name(first, flight));
        }
        return null;
    }

    // Of the flights that hold flight's repo (flight among them), the one that goes. Priority flights are outside the rule, and a
    // held flight (its plane up while it waits for another) cannot go, so it is never the one the others wait for: that would be a
    // flight waiting on the flight that waits on it.
    private static FleetFlight? FirstHolder(AdmissionInput input, FleetFlight flight)
    {
        var live = input.Flights.Where(f => f.Phase != AdmissionPhase.Landed).ToArray();
        var dependents = Dependents(live, live.ToDictionary(f => f.Key, StringComparer.Ordinal));
        return live.Where(f => f.HoldsRepo && !f.Priority && f.Phase != AdmissionPhase.Held && SameRepo(f, flight)).OrderBy(f => f, Ranking(dependents)).FirstOrDefault();
    }

    private static bool SameRepo(FleetFlight a, FleetFlight b) => a.Repo.Equals(b.Repo, StringComparison.OrdinalIgnoreCase);

    private static bool WantsRepo(FleetFlight flight) => flight.Phase == AdmissionPhase.Ready && !flight.HoldsRepo;

    // The flight a counted session belongs to (its identity is role:CODE), else its label; a peer's carries its node.
    private static string OpusBehind(FleetSession session, AdmissionRequest request)
    {
        var colon = session.Identity.IndexOf(':');
        var who = colon >= 0 && colon < session.Identity.Length - 1 ? session.Identity[(colon + 1)..] : session.Label;
        return session.Node.Equals(request.Node, StringComparison.OrdinalIgnoreCase) || request.Node is null ? who : $"{who} on {session.Node}";
    }

    private static string Name(FleetFlight flight, FleetFlight asker) =>
        flight.Node.Equals(asker.Node, StringComparison.OrdinalIgnoreCase) ? flight.Code : $"{flight.Code} on {flight.Node}";

    private static string HoldsBecause(FleetFlight flight) => flight.Phase switch
    {
        AdmissionPhase.Flying => flight.ByPlannerOnly ? "its planner is planning" : "a leg is flying",
        AdmissionPhase.InReview => "its PR is in review",
        AdmissionPhase.Fixing => "its PR is being fixed",
        _ => "its plane is up",
    };

    // Ordered first: by Priority (Urgent, High, Medium, unset, Low), then the person's place inside the level (QueueOrder, shared with QueuedFlight.Of), then the flights most others wait for, then the flights whose only
    // step left is their review (#1521: the step closest to landing, and a passed review frees the repo), then the older, then by code.
    private static IComparer<FleetFlight> Ranking(Dictionary<string, int> dependents) => Comparer<FleetFlight>.Create((a, b) =>
    {
        var byLevel = QueueOrder.Compare(a.Level, a.Place, b.Level, b.Place);
        if (byLevel != 0)
        {
            return byLevel;
        }
        var byDependents = dependents.GetValueOrDefault(b.Key).CompareTo(dependents.GetValueOrDefault(a.Key));
        if (byDependents != 0)
        {
            return byDependents;
        }
        var byReview = b.ReviewNext.CompareTo(a.ReviewNext);
        if (byReview != 0)
        {
            return byReview;
        }
        var bySince = (a.Since ?? DateTimeOffset.MaxValue).CompareTo(b.Since ?? DateTimeOffset.MaxValue);
        return bySince != 0 ? bySince : string.CompareOrdinal(a.Key, b.Key);
    });

    // How many live flights wait for each one, directly or through others (connections, folds and packages, never the repo).
    private static Dictionary<string, int> Dependents(FleetFlight[] live, Dictionary<string, FleetFlight> byKey)
    {
        var waiters = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var f in live)
        {
            foreach (var wait in f.Waits)
            {
                if (byKey.ContainsKey(KeyOf(wait.Node, wait.Code)))
                {
                    waiters.TryAdd(KeyOf(wait.Node, wait.Code), []);
                    waiters[KeyOf(wait.Node, wait.Code)].Add(f.Key);
                }
            }
        }
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in live)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { f.Key };
            var queue = new Queue<string>([f.Key]);
            while (queue.TryDequeue(out var at))
            {
                foreach (var next in waiters.GetValueOrDefault(at) ?? [])
                {
                    if (seen.Add(next))
                    {
                        queue.Enqueue(next);
                    }
                }
            }
            counts[f.Key] = seen.Count - 1;
        }
        return counts;
    }

    private sealed record Edge(string From, string To, WaitKind? Kind);

    // The wait-for graph: what a flight waits for, and for a flight that wants its repo, the flights that hold it.
    private static Dictionary<string, List<Edge>> Edges(FleetFlight[] live, Dictionary<string, FleetFlight> byKey)
    {
        var edges = live.ToDictionary(f => f.Key, _ => new List<Edge>(), StringComparer.Ordinal);
        foreach (var f in live)
        {
            foreach (var wait in f.Waits.Where(w => byKey.ContainsKey(KeyOf(w.Node, w.Code))))
            {
                edges[f.Key].Add(new Edge(f.Key, KeyOf(wait.Node, wait.Code), wait.Kind));
            }
            if (WantsRepo(f) && !f.Priority)
            {
                edges[f.Key].AddRange(live.Where(h => h.Key != f.Key && h.HoldsRepo && SameRepo(h, f)).Select(h => new Edge(f.Key, h.Key, null)));
            }
        }
        return edges;
    }

    // The edges of a cycle that runs back to <start>, or null when none does.
    private static List<Edge>? FindCycle(string start, Dictionary<string, List<Edge>> edges)
    {
        var path = new List<Edge>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        bool Walk(string at)
        {
            foreach (var edge in edges.GetValueOrDefault(at) ?? [])
            {
                path.Add(edge);
                if (edge.To == start || (visited.Add(edge.To) && Walk(edge.To)))
                {
                    return true;
                }
                path.RemoveAt(path.Count - 1);
            }
            return false;
        }
        return Walk(start) ? path : null;
    }

    // 'two PIL flights in the air: PIL12 waits for PIL15's package and PIL15 for the repo', and what is done about it.
    private static string CardText(List<Edge> cycle, Dictionary<string, FleetFlight> byKey, FleetFlight starts)
    {
        // Told from the flight after the repo's own edge, so it reads 'PIL12 waits for PIL15's package and PIL15 for the repo'.
        var repoAt = cycle.FindIndex(e => e.Kind is null);
        if (repoAt >= 0)
        {
            cycle = [.. cycle[(repoAt + 1)..], .. cycle[..(repoAt + 1)]];
        }
        var flights = cycle.Select(e => byKey[e.From]).ToArray();
        var prefixes = flights.Select(f => new string([.. f.Code.TakeWhile(char.IsLetter)])).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var count = flights.Length;
        var number = count switch { 2 => "two", 3 => "three", 4 => "four", _ => count.ToString(CultureInfo.InvariantCulture) };
        var head = $"{number} {(prefixes.Length == 1 && prefixes[0].Length > 0 ? prefixes[0].ToUpperInvariant() + " " : "")}flights in the air";
        var steps = cycle.Select((e, i) =>
        {
            var from = byKey[e.From];
            var to = byKey[e.To];
            var what = e.Kind switch
            {
                null => "the repo",
                WaitKind.Package => $"{to.Code}'s package",
                WaitKind.Fold => $"{to.Code} (folded in)",
                WaitKind.PeerConnection => $"{to.Code} on {to.Node} to land",
                _ => $"{to.Code} to land",
            };
            return i == 0 ? $"{from.Code} waits for {what}" : $"{from.Code} for {what}";
        }).ToArray();
        var joined = steps.Length == 1 ? steps[0] : string.Join(", ", steps[..^1]) + " and " + steps[^1];
        return $"{head}: {joined}; {starts.Code} starts to break the wait";
    }
}
