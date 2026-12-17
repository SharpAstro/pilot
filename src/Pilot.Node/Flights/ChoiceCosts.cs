using System.Globalization;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// What a choice that starts a paid session costs, in words (#955): the tokens and dollars of the last round of its leg, else the median of the
/// role's earlier runs on legs of the same size (of every run of the role, a PR's reviewer or fixer and a watchtower included, where there are too few), else no number; the model in a word; what the flight has used so far; and the week once it is
/// past <see cref="ReviewPlan.LightSevenDayPercent"/> %. Which choices start a paid session is <see cref="ChoiceConsequences"/>'s to say.
/// <para>
/// The figures come from <see cref="SpendLedger.Sessions"/>, one sum per session kept as messages arrive, and are worked into an
/// <see cref="Index"/> by <see cref="Refresh"/>, off the node's lock and only when the ledger's <see cref="SpendLedger.Version"/> moved. A
/// line is then a read of that index, which <c>NodeState.Available</c> does under its lock for each choice: nothing scans the ledger there or once per choice.
/// Figures are rounded to two digits, so a card is written again only when its text changes.
/// </para>
/// </summary>
public sealed class ChoiceCosts(SpendLedger ledger, RoleModels models, TimeProvider time)
{
    /// <summary>What the line reads of the node besides the index: the flight a target names or the one that owns its PR, a flight's legs, and the account's usage. Given by the caller, which holds the node's lock.</summary>
    public readonly record struct Facts(Func<string, FlightRow?> FlightOf, Func<string, IReadOnlyList<LegRow>> Legs, UsageRow? Usage);

    /// <summary>One run of a role: a round of a leg's worker, or one session of another role.</summary>
    private sealed record Run(long Tokens, long Twentieths, string? Model, int Round, DateTimeOffset At);

    private sealed record Median(long Tokens, long Twentieths, bool BySize);

    private sealed record FlightTotal(long Tokens, decimal Dollars, bool Priced);

    /// <summary>The ledger worked into what a line reads; immutable, replaced whole.</summary>
    private sealed class Index
    {
        public long Version { get; init; }

        public Dictionary<string, Run> Last { get; init; } = [];

        public Dictionary<(string Role, int Bucket), Median> Medians { get; init; } = [];

        public Dictionary<string, FlightTotal> Totals { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The fewest runs in a size bucket the median is taken from; with fewer, the role's runs as a whole are used.</summary>
    public const int MinBucketRuns = 3;

    private volatile Index? _index;

    /// <summary>The size bucket of a leg by its checklist length: up to 3 steps, 4 to 7, 8 and more.</summary>
    public static int Bucket(int checklistLength) => checklistLength <= 3 ? 0 : checklistLength <= 7 ? 1 : 2;

    private static string Key(string flight, string leg, string role) => $"{flight.ToUpperInvariant()}|{leg}|{role}";

    /// <summary>
    /// Works the ledger into the index when it changed since the last time (or there is none yet). Call it off the node's lock: it asks
    /// <paramref name="allLegs"/> once for the legs, which takes it.
    /// </summary>
    /// <returns>Whether the index was rebuilt, so the open cards are worth reading again.</returns>
    public bool Refresh(Func<IReadOnlyList<LegRow>> allLegs)
    {
        var version = ledger.Version;
        if (_index is { } held && held.Version == version)
        {
            return false;
        }
        var sessions = ledger.Sessions();
        var sizes = new Dictionary<(string Flight, string Leg), int>();
        foreach (var leg in allLegs())
        {
            sizes[(leg.Flight.ToUpperInvariant(), leg.Name)] = leg.Checklist.Length;
        }

        // A run is a round of a leg's worker (its validator and ticker are other roles), else one session. One of no flight (a PR's reviewer or fixer,
        // a watchtower) has "" for its flight: it counts in its role's median, and is no flight's last run.
        var runs = sessions.Where(s => s.Tokens > 0)
            .GroupBy(s => (Flight: (s.Flight ?? "").ToUpperInvariant(), Leg: s.Leg ?? "", s.Role, Which: s.Leg is null ? s.Session : s.Round.ToString(CultureInfo.InvariantCulture)))
            .Select(g =>
            {
                var latest = g.OrderBy(s => s.LastAt).Last();
                return (g.Key.Flight, g.Key.Leg, g.Key.Role,
                    Run: new Run(g.Sum(s => s.Tokens), g.Sum(s => s.Twentieths), latest.Model, latest.Round, g.Max(s => s.LastAt)));
            })
            .ToList();

        var last = new Dictionary<string, Run>(StringComparer.Ordinal);
        foreach (var group in runs.Where(r => r.Flight.Length > 0).GroupBy(r => Key(r.Flight, r.Leg, r.Role)))
        {
            // The last round of a leg is the highest; for a role with no leg, the latest session.
            last[group.Key] = group.OrderBy(r => r.Leg.Length > 0 ? r.Run.Round : 0).ThenBy(r => r.Run.At).Last().Run;
        }

        var medians = new Dictionary<(string Role, int Bucket), Median>();
        foreach (var role in runs.GroupBy(r => r.Role))
        {
            medians[(role.Key, -1)] = new Median(MedianOf(role.Select(r => r.Run.Tokens)), MedianOf(role.Select(r => r.Run.Twentieths)), BySize: false);
            var sized = role.Where(r => r.Leg.Length > 0 && sizes.ContainsKey((r.Flight, r.Leg)))
                .GroupBy(r => Bucket(sizes[(r.Flight, r.Leg)]));
            foreach (var bucket in sized.Where(b => b.Count() >= MinBucketRuns))
            {
                medians[(role.Key, bucket.Key)] = new Median(MedianOf(bucket.Select(r => r.Run.Tokens)), MedianOf(bucket.Select(r => r.Run.Twentieths)), BySize: true);
            }
        }

        var totals = new Dictionary<string, FlightTotal>(StringComparer.OrdinalIgnoreCase);
        foreach (var flight in sessions.Where(s => s.Flight is not null).GroupBy(s => s.Flight ?? "", StringComparer.OrdinalIgnoreCase))
        {
            totals[flight.Key] = new FlightTotal(flight.Sum(s => s.Tokens), flight.Sum(s => s.Dollars), flight.Any(s => s.Priced));
        }
        _index = new Index { Version = version, Last = last, Medians = medians, Totals = totals };
        return true;
    }

    private static long MedianOf(IEnumerable<long> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    // Whether the choice starts the flight's last leg again rather than a session of its own: a fix or one more round on a flight's own PR.
    private static bool StartsLastLeg(string verb, FlightRow? flight) => flight is not null && (verb is Verbs.FixPr or Verbs.AllowRound);

    /// <summary>The ledger role of the session a verb starts; null for a verb that starts none. <paramref name="flight"/> is the one its target names or that owns its PR.</summary>
    private static string? RoleOf(string verb, FlightRow? flight) => verb switch
    {
        _ when StartsLastLeg(verb, flight) => "worker",
        Verbs.StartLeg or Verbs.GoAround or Verbs.FlyAnyway or Verbs.Unground => "worker",
        Verbs.PlanFlight or Verbs.PlanLeg or Verbs.PlanIdea => "planner",
        Verbs.StartReview or Verbs.ReviewPr => "reviewer",
        Verbs.FixPr or Verbs.AllowRound or Verbs.KeepFixPatch => "fixer",
        Verbs.RestartWatchtower => "watchtower",
        _ => null,
    };

    private static string Plural(string role) => role switch
    {
        "worker" => "worker runs",
        "planner" => "planner runs",
        "reviewer" => "reviews",
        "fixer" => "fixer runs",
        _ => "watchtower runs",
    };

    /// <summary>The flight code and leg a <c>flight/CODE</c> or <c>flight/CODE/leg</c> target names; null code for any other target.</summary>
    private static (string? Code, string? Leg) Parse(string target)
    {
        if (!target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            return (null, null);
        }
        var rest = target[Verbs.FlightTargetPrefix.Length..];
        var slash = rest.IndexOf('/');
        return slash < 0 ? (rest, null) : (rest[..slash], rest[(slash + 1)..]);
    }

    /// <summary>
    /// <paramref name="choices"/> with each one's <see cref="CardChoice.Cost"/> set to what <see cref="Line"/> says (null where it says nothing).
    /// The same array comes back when no cost changed, so a comparison against the stored choices stays stable.
    /// </summary>
    public CardChoice[] Put(CardChoice[] choices, string? cardKind, Facts facts)
    {
        CardChoice[]? result = null;
        for (var i = 0; i < choices.Length; i++)
        {
            var line = Line(choices[i], cardKind, facts);
            if (string.Equals(choices[i].Cost, line, StringComparison.Ordinal))
            {
                continue;
            }
            result ??= [.. choices];
            result[i] = choices[i] with { Cost = line };
        }
        return result ?? choices;
    }

    /// <summary>The cost line of <paramref name="choice"/>, or null for one that starts no paid session (or before the first <see cref="Refresh"/>).</summary>
    public string? Line(CardChoice choice, string? cardKind, Facts facts)
    {
        if (_index is not { } index || !ChoiceConsequences.StartsPaidSession(choice) || ChoiceStatus.IsChip(choice.Status))
        {
            return null;
        }
        var (named, legName) = Parse(choice.Target);
        var flight = facts.FlightOf(choice.Target);
        if (RoleOf(choice.Verb, flight) is not { } role)
        {
            return null;
        }
        // A PR's target names no flight; the one that owns it is whose total and last leg count.
        var code = named ?? flight?.Code;
        IReadOnlyList<LegRow> legs = code is null ? [] : facts.Legs(code);
        // A leg the target names; the last leg where that is what flies again; for a flight's next step (Fly now, an unground) the first leg still to fly.
        var leg = role != "worker" ? null
            : StartsLastLeg(choice.Verb, flight) ? legs.OrderBy(l => l.Order).LastOrDefault()
            : legName is not null ? legs.FirstOrDefault(l => l.Name == legName)
            : legs.OrderBy(l => l.Order).FirstOrDefault(l => l.State is LegState.Planned or LegState.Failed);
        var key = code is null ? null : Key(code, role == "worker" ? leg?.Name ?? "" : "", role);
        var last = key is not null && index.Last.TryGetValue(key, out var run) ? run : null;

        var model = role switch
        {
            "worker" => leg is not null ? models.WorkerFor(leg.Model, leg.Effort, leg.GoArounds + 1).Model : models.Model(RoleModels.Worker),
            "planner" => models.Model(RoleModels.Planner),
            "reviewer" when code is null => models.Model(RoleModels.Reviewer),
            "reviewer" => models.ReviewerModelFor(ReviewDepth.Standard, (flight?.ReviewRounds?.Length ?? 0) + 1, legs.OrderBy(l => l.Order).LastOrDefault()?.Model),
            "watchtower" => models.Model(RoleModels.Watchtower),
            // A PR's fixer runs on the worker's model (PrReviews.Fixer).
            "fixer" => models.Model(RoleModels.Worker),
            _ => null,
        } ?? last?.Model;

        var words = new List<string>();
        if (last is not null)
        {
            words.Add(Estimate(last.Tokens, last.Twentieths, model, Reason(last.Model, model)));
        }
        else
        {
            var bucket = leg is not null ? Bucket(leg.Checklist.Length) : -1;
            if (index.Medians.TryGetValue((role, bucket), out var median) || index.Medians.TryGetValue((role, -1), out median))
            {
                words.Add(Estimate(median.Tokens, median.Twentieths, model, $"the median of earlier {Plural(role)}{(median.BySize ? " on legs this size" : "")}."));
            }
            else
            {
                words.Add("No earlier run to go by, so no cost is shown.");
            }
        }
        if (code is not null && index.Totals.TryGetValue(code, out var total) && total.Tokens > 0)
        {
            words.Add($"{flight?.Code ?? code} has used {(total.Priced ? Money(total.Dollars) : Tokens(total.Tokens) + " tokens")} so far.");
        }
        if (ReviewPlan.Share(facts.Usage, facts.Usage?.SevenDay, time.GetUtcNow()) is { } week && week > ReviewPlan.LightSevenDayPercent)
        {
            words.Add($"The week is {week.ToString("0", CultureInfo.InvariantCulture)} % spent.");
        }
        return string.Join(' ', words);
    }

    private static string Reason(string? lastModel, string? model) =>
        Verbs.ModelFamily(lastModel) is { } was && Verbs.ModelFamily(model) is { } now && was != now ? $"going by its last run on {was}."
        : Verbs.ModelFamily(lastModel) is null && Verbs.ModelFamily(model) is not null ? "going by its last run."
        : "like its last run.";

    private static string Estimate(long tokens, long twentieths, string? model, string reason)
    {
        var dollars = ModelPrices.Dollars(twentieths, model);
        var family = Verbs.ModelFamily(model);
        return $"About {Tokens(tokens)} tokens{(dollars is { } d ? $" ({Estimated(d)})" : "")}{(family is null ? "" : $" on {family}")}, {reason}";
    }

    // Two significant digits, so a figure that moves a little leaves the text alone.
    private static double Round2(double value)
    {
        if (value <= 0)
        {
            return 0;
        }
        var scale = Math.Pow(10, Math.Floor(Math.Log10(value)) - 1);
        return Math.Round(value / scale) * scale;
    }

    /// <summary>A token count to two digits: <c>950</c>, <c>180k</c>, <c>1.8M</c>.</summary>
    public static string Tokens(long tokens)
    {
        var rounded = Round2(tokens);
        return rounded >= 1_000_000 ? $"{(rounded / 1_000_000).ToString("0.#", CultureInfo.InvariantCulture)}M"
            : rounded >= 1000 ? $"{(rounded / 1000).ToString("0.#", CultureInfo.InvariantCulture)}k"
            : rounded.ToString("0", CultureInfo.InvariantCulture);
    }

    /// <summary>A dollar figure to two digits, as an estimate: <c>~$2.40</c>, <c>~$11</c>.</summary>
    public static string Estimated(decimal dollars) => dollars < 0.005m ? "under $0.01" : "~" + Money(dollars);

    /// <summary>A dollar figure to two digits: <c>$2.40</c>, <c>$11</c>, <c>$1200</c>.</summary>
    public static string Money(decimal dollars)
    {
        var rounded = Round2((double)dollars);
        return rounded < 0.005 ? "$0.00" : rounded < 10 ? "$" + rounded.ToString("0.00", CultureInfo.InvariantCulture) : "$" + rounded.ToString("0", CultureInfo.InvariantCulture);
    }
}
